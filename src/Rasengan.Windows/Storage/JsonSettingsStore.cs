using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Rasengan.Core.Abstractions;
using Rasengan.Core.Mistral;
using Rasengan.Core.Models;

namespace Rasengan.Windows.Storage;

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _filePath;

    public JsonSettingsStore(string? directoryPath = null)
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string baseDir = directoryPath ?? Path.Combine(localAppData, "Rasengan");
        Directory.CreateDirectory(baseDir);
        _filePath = Path.Combine(baseDir, "settings.json");
    }

    public RasenganSettings Load()
    {
        try
        {
            if (File.Exists(_filePath))
            {
                string json = File.ReadAllText(_filePath);
                RasenganSettings? loaded = JsonSerializer.Deserialize<RasenganSettings>(json, JsonOptions);
                if (loaded is not null)
                {
                    bool dirty = false;
                    string normalizedStt = VoxtralRealtimeSttClient.NormalizeSttModelId(loaded.SttModel);
                    if (!string.Equals(loaded.SttModel, normalizedStt, StringComparison.Ordinal))
                    {
                        loaded.SttModel = normalizedStt;
                        dirty = true;
                    }

                    // Upgrade legacy default voice to native Voxtral 3.1 responsive voice
                    if (string.Equals(loaded.VoiceId, "en_paul_neutral", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.VoiceId = "voice_3150";
                        dirty = true;
                    }

                    if (loaded.IdleMicDisconnectSeconds >= 45)
                    {
                        loaded.IdleMicDisconnectSeconds = 12;
                        dirty = true;
                    }

                    // Keep ultra-snappy STT streaming latency (100ms) for near-instant time-to-action
                    if (loaded.TargetStreamingDelayMs == 320 || loaded.TargetStreamingDelayMs == 160 || loaded.TargetStreamingDelayMs == 120)
                    {
                        loaded.TargetStreamingDelayMs = 100;
                        dirty = true;
                    }

                    if (loaded.CaptureMaxDimension > 1600 || loaded.CaptureMaxDimension < 960)
                    {
                        loaded.CaptureMaxDimension = 1280;
                        dirty = true;
                    }

                    if (loaded.JpegQuality > 88 || loaded.JpegQuality < 55)
                    {
                        loaded.JpegQuality = 76;
                        dirty = true;
                    }

                    if (string.Equals(loaded.VisionModel, "mistral-small-latest", StringComparison.OrdinalIgnoreCase))
                    {
                        loaded.VisionModel = "mistral-5-flash";
                        dirty = true;
                    }

                    // Enforce wake-word-only default (continuous listening off unless explicitly configured)
                    if (!json.Contains("\"ActivationMode\"", StringComparison.Ordinal))
                    {
                        loaded.ActivationMode = VoiceActivationMode.WakeWordOnly;
                        loaded.HandsFreeVoiceEnabled = false;
                        dirty = true;
                    }

                    // Schema v9 migration: fast 1024px Q64 vision (~75KB) + 1px UIA snapping + zoom_region on demand,
                    // silent TTS off by default, clean left-middle big one-liner answers
                    bool hasSchemaKey = json.Contains("\"SettingsSchemaVersion\"", StringComparison.Ordinal);
                    if (!hasSchemaKey || loaded.SettingsSchemaVersion < 9)
                    {
                        if (string.IsNullOrWhiteSpace(loaded.WakePhrase) ||
                            string.Equals(loaded.WakePhrase.Trim(), "Ninjutsu, activate.", StringComparison.OrdinalIgnoreCase))
                        {
                            loaded.WakePhrase = "activate";
                        }

                        if (!hasSchemaKey || loaded.SettingsSchemaVersion < 4)
                        {
                            loaded.RequireApprovalForRiskyActions = false;
                            loaded.AnimateCursorGlide = false;
                            loaded.ShowAgentCursor = true;
                        }

                        if (!hasSchemaKey || loaded.SettingsSchemaVersion < 5)
                        {
                            loaded.ShowScreenAura = false;
                        }

                        if (!hasSchemaKey || loaded.SettingsSchemaVersion < 6)
                        {
                            if (loaded.IdleMicDisconnectSeconds > 15 || loaded.IdleMicDisconnectSeconds <= 0)
                            {
                                loaded.IdleMicDisconnectSeconds = 12;
                            }
                        }

                        if (!hasSchemaKey || loaded.SettingsSchemaVersion < 8)
                        {
                            loaded.VoiceOutputEnabled = false;
                            loaded.ShowShortChat = true;
                            if (loaded.MaxStepsPerTurn < 24)
                            {
                                loaded.MaxStepsPerTurn = 24;
                            }
                        }

                        // v9: tight 1024px / Q64 (~75KB) vision payload cuts upload & prefill latency nearly in half
                        loaded.CaptureMaxDimension = 1024;
                        loaded.JpegQuality = 64;
                        loaded.SettingsSchemaVersion = 9;
                        dirty = true;
                    }

                    // Schema v10 migration: Smart Text-First UIA Vision, Zero-Model Post-Action Verification, Multi-Provider support
                    if (loaded.SettingsSchemaVersion < 10)
                    {
                        if (!json.Contains("\"SmartTextFirstVision\"", StringComparison.Ordinal))
                        {
                            loaded.SmartTextFirstVision = true;
                        }

                        if (!json.Contains("\"VerifyActionsBeforeDone\"", StringComparison.Ordinal))
                        {
                            loaded.VerifyActionsBeforeDone = true;
                        }

                        if (string.IsNullOrWhiteSpace(loaded.ProviderPreset))
                        {
                            loaded.ProviderPreset = "Mistral";
                        }

                        if (string.IsNullOrWhiteSpace(loaded.ApiBaseUrl))
                        {
                            loaded.ApiBaseUrl = "https://api.mistral.ai";
                        }

                        loaded.SettingsSchemaVersion = 10;
                        dirty = true;
                    }

                    if (string.IsNullOrWhiteSpace(loaded.ProviderPreset))
                    {
                        loaded.ProviderPreset = "Mistral";
                        dirty = true;
                    }

                    if (string.IsNullOrWhiteSpace(loaded.ApiBaseUrl))
                    {
                        loaded.ApiBaseUrl = "https://api.mistral.ai";
                        dirty = true;
                    }

                    if (string.IsNullOrWhiteSpace(loaded.WakePhrase))
                    {
                        loaded.WakePhrase = "activate";
                        dirty = true;
                    }

                    if (dirty)
                    {
                        Save(loaded);
                    }

                    return loaded;
                }
            }
        }
        catch
        {
        }

        return new RasenganSettings();
    }

    public void Save(RasenganSettings settings)
    {
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string tempPath = _filePath + ".tmp";
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, _filePath, overwrite: true);
    }
}
