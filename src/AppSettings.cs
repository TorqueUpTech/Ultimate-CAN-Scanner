using System.IO;
using System.Text.Json;
using IxxatCanTool.Can.Obdx;

namespace IxxatCanTool;

/// <summary>
/// Tiny persisted user-preference store (JSON under %LOCALAPPDATA%). The app had no settings
/// layer; this holds the handful of choices worth surviving a restart. Reads and writes never
/// throw — a missing/corrupt file just yields defaults — so a preference is best-effort, not a
/// hard dependency of any feature.
/// </summary>
public sealed class AppSettings
{
    /// <summary>OBDX receive-width classification (see <see cref="ObdxRxIdWidth"/>).</summary>
    public ObdxRxIdWidth ObdxRxIdWidth { get; set; } = ObdxRxIdWidth.Auto;

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "IxxatCanTool", "settings.json");

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };

    /// <summary>Process-wide instance, loaded once on first access.</summary>
    public static AppSettings Current { get; } = Load();

    private static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), JsonOpts)
                       ?? new AppSettings();
        }
        catch { /* corrupt/unreadable — fall back to defaults */ }
        return new AppSettings();
    }

    /// <summary>Persist the current values. Best-effort: swallows IO errors.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { /* disk full / permissions — a lost preference is not fatal */ }
    }
}
