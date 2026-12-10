using System.IO;
using System.Text.Json;

namespace PythonMonitor;

public sealed partial class MainWindow
{
    private string healthTuningStatus = "";

    private Settings ReadTunedSettings(Settings original)
    {
        string local = Path.GetDirectoryName(LocalApi.DefaultConnectionDirectory())!;
        string planPath = Path.Combine(local, "upgrade-profile-tuning.json");
        if (!File.Exists(planPath)) return original;
        try
        {
            var result = LocalHealthTuning.ApplyToFile(original, ConfigPath, planPath, Path.Combine(local, "settings-backups"));
            if (result.AlreadyApplied) { healthTuningStatus = "Local health tuning already applied"; return original; }
            healthTuningStatus = $"Local health tuning applied ({result.ChangedFields} fields)";
            return result.Settings;
        }
        catch (Exception ex) { monitorIssue = "Local health tuning was not applied: " + Files.Redact(ex.Message); return original; }
    }

    private void SaveHealthRules(Worker worker, Profile candidate)
    {
        RequireEditableOrder();
        worker.ApplyHealth(candidate, () =>
        {
            if (File.Exists(ConfigPath)) LocalHealthTuning.PrivateBackup(ConfigPath, Path.Combine(App.DataRoot, "xapr", "health-settings-backups"));
            Save();
        });
    }
}
