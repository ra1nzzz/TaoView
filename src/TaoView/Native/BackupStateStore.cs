using System.IO;
using System.Text.Json;

namespace TaoView.Native;

public sealed class NativeBackupState
{
    public bool? OriginalTaskbarAutoHide { get; set; }
    public bool? OriginalDesktopIconsVisible { get; set; }
    public int? OriginalMinAnimate { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// Thread-safe, atomic JSON backup ledger for all OS state modified by TaoView.
/// Ensures original Windows settings can always be restored even after an unclean crash.
/// </summary>
public static class BackupStateStore
{
    private static readonly object SyncRoot = new();
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static NativeBackupState Load(string backupFilePath)
    {
        lock (SyncRoot)
        {
            try
            {
                if (File.Exists(backupFilePath))
                {
                    var json = File.ReadAllText(backupFilePath);
                    var state = JsonSerializer.Deserialize<NativeBackupState>(json);
                    if (state is not null) return state;
                }
            }
            catch
            {
                // Ignore corrupt backup file and recreate cleanly
            }
            return new NativeBackupState();
        }
    }

    public static void Update(string backupFilePath, Action<NativeBackupState> mutate)
    {
        lock (SyncRoot)
        {
            var state = Load(backupFilePath);
            mutate(state);
            state.UpdatedAtUtc = DateTime.UtcNow;

            var dir = Path.GetDirectoryName(backupFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var tmp = backupFilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(state, JsonOptions));
            File.Move(tmp, backupFilePath, overwrite: true);
        }
    }
}
