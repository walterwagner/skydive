namespace Skydive.Win32;

/// <summary>
/// Offline Windows SAPI text-to-speech (prefers pt-BR voice when installed).
/// Non-blocking async speech with instant cancellation on Esc or Ctrl+Space.
/// </summary>
public sealed class SpeechService : IDisposable
{
    private const int SVSFlagsAsync = 1;
    private const int SVSFPurgeBeforeSpeak = 2;
    private dynamic? _voice;

    public SpeechService()
    {
        try
        {
            var type = Type.GetTypeFromProgID("SAPI.SpVoice");
            if (type is not null)
            {
                _voice = Activator.CreateInstance(type);
                SelectPreferredVoice("pt-BR");
            }
        }
        catch
        {
            _voice = null;
        }
    }

    public void SelectPreferredVoice(string langPrefix)
    {
        if (_voice is null) return;
        try
        {
            var voices = _voice.GetVoices();
            int count = voices.Count;
            for (var i = 0; i < count; i++)
            {
                var token = voices.Item(i);
                string desc = token.GetDescription() ?? "";
                if (desc.Contains("Portuguese", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Maria", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains("Daniel", StringComparison.OrdinalIgnoreCase)
                    || desc.Contains(langPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    _voice.Voice = token;
                    return;
                }
            }
        }
        catch { }
    }

    public void Speak(string text)
    {
        if (_voice is null || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            _voice.Speak(text, SVSFlagsAsync | SVSFPurgeBeforeSpeak);
        }
        catch { }
    }

    public void Stop()
    {
        if (_voice is null) return;
        try
        {
            _voice.Speak("", SVSFlagsAsync | SVSFPurgeBeforeSpeak);
        }
        catch { }
    }

    public void Dispose() => Stop();
}
