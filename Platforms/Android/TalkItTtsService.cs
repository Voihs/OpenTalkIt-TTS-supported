using System;
using System.Threading;
using Android.App;
using Android.Media;
using Android.Speech.Tts;
using Android.Util;
using TiSpeech;

namespace OpenTalkIt.Android;

[Service(Name = "io.github.glebasos.opentalkit.TalkItTtsService")]
public sealed class TalkItTtsService : TextToSpeechService
{
    private const string LogTag = "OpenTalkItTts";
    private const int LanguageAvailable = 0;
    private const int LanguageNotSupported = -2;
    private const int AudioChunkSize = 8192;
    private const int FallbackPitch = 350;
    private const int FallbackSpeed = 130;

    private readonly object _requestGate = new();
    private readonly object _synthesisGate = new();
    private NativeTiSpeechBackend? _backend;
    private CancellationTokenSource? _activeRequest;

    public override void OnCreate()
    {
        base.OnCreate();

        var backend = new NativeTiSpeechBackend(new AndroidPcmPlayer());
        if (!backend.Open(TiLanguageFlags.English))
            Log.Warn(LogTag, backend.UnavailableReason ?? "The English speech engine could not be opened.");
        _backend = backend;
    }

    protected override string[] OnGetLanguage() => ["eng", "USA", ""];

    protected override int OnIsLanguageAvailable(string? language, string? country, string? variant) =>
        IsEnglish(language) ? LanguageAvailable : LanguageNotSupported;

    protected override int OnLoadLanguage(string? language, string? country, string? variant) =>
        OnIsLanguageAvailable(language, country, variant);

    protected override void OnSynthesizeText(SynthesisRequest? request, ISynthesisCallback? callback)
    {
        if (callback is null)
        {
            Log.Error(LogTag, "Android supplied no synthesis callback.");
            return;
        }

        if (request is null)
        {
            Log.Error(LogTag, "Android supplied no synthesis request.");
            callback.Error();
            return;
        }

        var backend = _backend;
        if (backend is not ITiPcmRenderer { CanRender: true } renderer)
        {
            Log.Error(LogTag, backend?.UnavailableReason ?? "The speech renderer is unavailable.");
            callback.Error();
            return;
        }

        var text = request.Text;
        if (string.IsNullOrWhiteSpace(text) || !IsEnglish(request.Language))
        {
            callback.Error();
            return;
        }

        using var requestCancellation = new CancellationTokenSource();
        lock (_requestGate)
            _activeRequest = requestCancellation;

        try
        {
            TiSynthesisResult audio;
            lock (_synthesisGate)
            {
                backend.SetPersonality(TiPersonality.Child);
                backend.SetPitch(ScaleSetting(FallbackPitch, request.Pitch));
                backend.SetRate(ScaleSetting(FallbackSpeed, request.SpeechRate));
                backend.SetLanguage(TiLanguage.English);
                backend.SetF0Style(TiF0Style.Sung);
                backend.SetVoicingMode(TiVoicingMode.Breathy);

                audio = renderer.RenderAsync(text, requestCancellation.Token).GetAwaiter().GetResult();
            }

            requestCancellation.Token.ThrowIfCancellationRequested();
            if (!audio.IsSuccess || audio.Samples is null)
            {
                Log.Error(LogTag, audio.Message ?? audio.Status.ToString());
                callback.Error();
                return;
            }

            callback.Start(audio.SampleRate, Encoding.Pcm8bit, 1);
            for (var offset = 0; offset < audio.Samples.Length; offset += AudioChunkSize)
            {
                requestCancellation.Token.ThrowIfCancellationRequested();
                callback.AudioAvailable(audio.Samples, offset,
                    Math.Min(AudioChunkSize, audio.Samples.Length - offset));
            }
            callback.Done();
        }
        catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Log.Error(LogTag, ex.ToString());
            callback.Error();
        }
        finally
        {
            lock (_requestGate)
            {
                if (ReferenceEquals(_activeRequest, requestCancellation))
                    _activeRequest = null;
            }
        }
    }

    protected override void OnStop()
    {
        lock (_requestGate)
            _activeRequest?.Cancel();
    }

    public override void OnDestroy()
    {
        OnStop();
        lock (_synthesisGate)
        {
            _backend?.Dispose();
            _backend = null;
        }
        base.OnDestroy();
    }

    private static bool IsEnglish(string? language) =>
        string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(language, "eng", StringComparison.OrdinalIgnoreCase);

    private static int ScaleSetting(int baseline, int adjustment)
    {
        var scaled = (long)baseline * Math.Max(1, adjustment) / 100;
        return (int)Math.Clamp(scaled, 1, int.MaxValue);
    }
}
