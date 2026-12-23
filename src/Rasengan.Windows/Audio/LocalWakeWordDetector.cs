using System.Globalization;
using System.Speech.Recognition;
using Rasengan.Core.Abstractions;

namespace Rasengan.Windows.Audio;

/// <summary>
/// 100% offline, local-only Windows SAPI wake-word detector (default: "activate").
/// Never writes audio to disk, never buffers audio, and never opens any network connection.
/// Uses a targeted wake-phrase grammar paired with a background dictation rejection grammar
/// so ordinary room speech does not false-trigger.
/// </summary>
public sealed class LocalWakeWordDetector : IWakeWordDetector
{
    private readonly object _lock = new();
    private SpeechRecognitionEngine? _engine;
    private volatile bool _isListening;
    private string _activePhrase = "activate";
    private DateTimeOffset _lastTriggerUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public event Action<string, float>? WakeWordDetected;
    public event Action<string>? StatusMessage;

    public bool IsListening => _isListening;
    public bool IsAvailable { get; private set; }

    public LocalWakeWordDetector()
    {
        try
        {
            IsAvailable = SpeechRecognitionEngine.InstalledRecognizers().Count > 0;
        }
        catch
        {
            IsAvailable = false;
        }
    }

    public void Start(string wakePhrase)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }

            string normalized = string.IsNullOrWhiteSpace(wakePhrase) ? "activate" : wakePhrase.Trim();
            if (_isListening && string.Equals(_activePhrase, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            StopCoreLocked();
            _activePhrase = normalized;

            try
            {
                RecognizerInfo? recognizer = SelectBestRecognizer();
                if (recognizer is null)
                {
                    IsAvailable = false;
                    StatusMessage?.Invoke("Local Windows speech recognizer unavailable — use manual Push-to-Talk (Ctrl+Alt+Space).");
                    return;
                }

                IsAvailable = true;
                var engine = new SpeechRecognitionEngine(recognizer);
                engine.LoadGrammar(BuildWakePhraseGrammar(normalized, recognizer.Culture));

                // Dictation grammar absorbs non-matching background speech so normal room speech does not false-trigger.
                // Note: SAPI forbids setting Priority on DictationGrammar (throws NotSupportedException); use Weight only.
                try
                {
                    var rejectGrammar = new DictationGrammar
                    {
                        Name = "BackgroundReject",
                        Weight = 0.50f
                    };
                    engine.LoadGrammar(rejectGrammar);
                }
                catch
                {
                }

                engine.SpeechRecognized += OnSpeechRecognized;
                engine.RecognizeCompleted += OnRecognizeCompleted;
                engine.SetInputToDefaultAudioDevice();
                engine.RecognizeAsync(RecognizeMode.Multiple);

                _engine = engine;
                _isListening = true;
            }
            catch (Exception ex)
            {
                StopCoreLocked();
                StatusMessage?.Invoke($"Local wake-word unavailable ({ex.Message}) — use manual Push-to-Talk (Ctrl+Alt+Space).");
            }
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopCoreLocked();
        }
    }

    public static IReadOnlyList<string> ExpandWakePhraseVariants(string phrase)
    {
        string clean = phrase
            .Replace(",", " ", StringComparison.Ordinal)
            .Replace(".", " ", StringComparison.Ordinal)
            .Replace("!", " ", StringComparison.Ordinal)
            .Replace("?", " ", StringComparison.Ordinal)
            .Trim();

        while (clean.Contains("  ", StringComparison.Ordinal))
        {
            clean = clean.Replace("  ", " ", StringComparison.Ordinal);
        }

        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(clean))
        {
            variants.Add(clean);
        }

        // Phonetic helper variants for the Japanese loanword "Ninjutsu" in en-US SAPI lexicon
        if (clean.Contains("ninjutsu", StringComparison.OrdinalIgnoreCase))
        {
            variants.Add(clean.Replace("ninjutsu", "nin jutsu", StringComparison.OrdinalIgnoreCase));
            variants.Add(clean.Replace("ninjutsu", "nin jitsu", StringComparison.OrdinalIgnoreCase));
            variants.Add(clean.Replace("ninjutsu", "ninjutsu", StringComparison.OrdinalIgnoreCase));
        }

        if (variants.Count == 0)
        {
            variants.Add("activate");
        }

        return variants.ToArray();
    }

    private static Grammar BuildWakePhraseGrammar(string wakePhrase, CultureInfo culture)
    {
        IReadOnlyList<string> variants = ExpandWakePhraseVariants(wakePhrase);
        var choices = new Choices(variants.ToArray());

        var gb = new GrammarBuilder(choices)
        {
            Culture = culture
        };

        return new Grammar(gb)
        {
            Name = "RasenganWakeWord",
            Priority = 100,
            Weight = 1.0f
        };
    }

    private static RecognizerInfo? SelectBestRecognizer()
    {
        var installed = SpeechRecognitionEngine.InstalledRecognizers();
        if (installed.Count == 0)
        {
            return null;
        }

        return installed.FirstOrDefault(static r => r.Culture.Name.Equals("en-US", StringComparison.OrdinalIgnoreCase))
               ?? installed.FirstOrDefault(static r => r.Culture.TwoLetterISOLanguageName.Equals("en", StringComparison.OrdinalIgnoreCase))
               ?? installed[0];
    }

    private void OnSpeechRecognized(object? sender, SpeechRecognizedEventArgs e)
    {
        if (!_isListening || e.Result is null)
        {
            return;
        }

        if (e.Result.Grammar?.Name != "RasenganWakeWord")
        {
            return;
        }

        // Confidence gate rejects random mumbling / similar words while staying super responsive to "activate"
        if (e.Result.Confidence < 0.62f)
        {
            return;
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        if ((now - _lastTriggerUtc).TotalMilliseconds < 1200)
        {
            return;
        }

        _lastTriggerUtc = now;
        string matchedText = e.Result.Text;
        float confidence = e.Result.Confidence;

        // Dispatch off the SAPI callback thread so Stop() never deadlocks SAPI
        ThreadPool.QueueUserWorkItem(_ => WakeWordDetected?.Invoke(matchedText, confidence));
    }

    private void OnRecognizeCompleted(object? sender, RecognizeCompletedEventArgs e)
    {
        if (e.Error is not null && _isListening)
        {
            StatusMessage?.Invoke($"Local wake-word paused ({e.Error.Message}) — manual Push-to-Talk still active.");
        }
    }

    private void StopCoreLocked()
    {
        _isListening = false;
        if (_engine is null)
        {
            return;
        }

        try
        {
            _engine.SpeechRecognized -= OnSpeechRecognized;
            _engine.RecognizeCompleted -= OnRecognizeCompleted;
            _engine.RecognizeAsyncCancel();
            _engine.SetInputToNull();
            _engine.Dispose();
        }
        catch
        {
        }

        _engine = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            StopCoreLocked();
        }
    }
}
