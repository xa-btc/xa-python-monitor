using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace PythonMonitor;

internal static class OvernightHealthTests
{
    internal static void Run(Action<bool, string> check)
    {
        var profile = new Profile { ErrorGroupContains = ["[NETWORK ERROR]", "[OPTIONAL ERROR]"], RedactValues = ["test-private-key"] };
        var options = new MonitorOptions(); var episodes = new ErrorEpisodes(); var at = DateTimeOffset.UtcNow;
        episodes.Observe(profile, "stdout", "2026-10-22 01:00:00 ERROR [NETWORK ERROR] test-private-key at 0x1234", at);
        var first = episodes.TakeDue(0, options)!;
        check(first.Occurrences == 1 && !first.Line.Contains("test-private-key") && first.Line.Contains("[hidden]"), "Error evidence retains the trigger and redacts configured secrets");
        episodes.Observe(profile, "stdout", "2026-10-22 01:01:00 ERROR [NETWORK ERROR] address 0x5678", at.AddSeconds(1));
        check(episodes.TakeDue(300, options) == null, "Repeated failures in the same configured group do not create five-minute duplicate alerts");
        episodes.Observe(profile, "stderr", "[OPTIONAL ERROR] endpoint returned HTML", at.AddSeconds(2));
        check(episodes.TakeDue(20, options) == null, "Distinct errors retain the configured minimum report interval");
        var second = episodes.TakeDue(300, options)!;
        check(second.Group == "[OPTIONAL ERROR]" && second.LastSeen == at.AddSeconds(2) && second.Line.Contains("returned HTML"), "A delayed report retains its actual trigger time and message rather than relying on an unrelated recent tail");
        options.RepeatErrorAlertsEnabled = true;
        check(episodes.TakeDue(600, options)?.Occurrences == 2 && episodes.TakeDue(900, options) == null, "Optional repeat alerts require fresh repeated error output and never repeat solely because time elapsed");
        var fallback = new ErrorEpisodes(); options.RepeatErrorAlertsEnabled = false;
        fallback.Observe(new Profile(), "stdout", "2026-10-22 01:00:00 [ERROR] failed 0x1234", at); fallback.TakeDue(0, options);
        fallback.Observe(new Profile(), "stdout", "2026-10-22 01:01:00 [ERROR] failed 0x5678", at);
        check(fallback.TakeDue(300, options) == null, "Default grouping normalizes timestamps and memory addresses");

        var incident = new Incident("test", "test", "Synthetic", "Error", "Failure observed", at, ["private-tail"], [], new("group", at, at, 1, "stderr", "private-trigger"));
        check(!NotificationQueue.FormatContent(incident, false).Contains("private-"), "Trigger evidence respects the existing Discord output opt-in");
        check(NotificationQueue.FormatContent(incident, true).Contains("private-trigger") && NotificationQueue.FormatContent(incident, true).Contains("private-tail"), "Opted-in Discord output includes the causal error even when it is absent from the recent tail");
        var legacy = JsonSerializer.Deserialize<Incident>("{\"Id\":\"legacy\",\"ProfileId\":\"p\",\"Name\":\"n\",\"Kind\":\"Error\",\"Detail\":\"d\",\"At\":\"2026-10-22T00:00:00Z\",\"Tail\":[],\"CrashFiles\":[]}");
        check(legacy?.Error == null, "Existing queued incident JSON remains readable without the new optional evidence field");

        var original = new Settings { Profiles = [new Profile { Name = "Synthetic tuning", Script = @"C:\test\unexecuted.py", AutoStart = true, RedactValues = ["fake-private"] }], ProtectedWebhook = "fake-protected", OutputDoubleHeight = true };
        var worker = original.Profiles[0];
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, profiles = new[] { new { id = worker.Id, script = worker.Script,
            before = new { MonitorInactivity = (bool?)null, ErrorGroupContains = (string[]?)null },
            changes = new { MonitorInactivity = false, ErrorGroupContains = new[] { "[OPTIONAL ERROR]" } } } } });
        var result = LocalHealthTuning.Prepare(original, bytes);
        check(result.ChangedFields == 2 && !result.Settings.Profiles[0].MonitorInactivity && original.Profiles[0].MonitorInactivity, "Startup tuning applies to a candidate without mutating the original settings");
        check(result.Settings.Profiles[0].AutoStart && result.Settings.Profiles[0].RedactValues.SequenceEqual(worker.RedactValues) && result.Settings.ProtectedWebhook == original.ProtectedWebhook && result.Settings.OutputDoubleHeight && result.Settings.Recovery.GetPolicy() == original.Recovery.GetPolicy(), "Startup tuning preserves startup selections, credentials, recovery and view preferences");
        result.Settings.Profiles[0].MonitorInactivity = true;
        check(LocalHealthTuning.Prepare(result.Settings, bytes).AlreadyApplied && result.Settings.Profiles[0].MonitorInactivity, "A recorded plan hash never reapplies tuning over a later deliberate user edit");
        check(LocalHealthTuning.Prepare(original, Encoding.UTF8.GetPreamble().Concat(bytes).ToArray()).ChangedFields == 2, "Startup tuning accepts Windows UTF-8 BOM files");
        var bad = JsonNode.Parse(bytes)!.AsObject(); bad["profiles"]![0]!["before"]!["MonitorInactivity"] = false;
        bool rejected = false; try { LocalHealthTuning.Prepare(original, Encoding.UTF8.GetBytes(bad.ToJsonString())); } catch (InvalidDataException) { rejected = true; }
        check(rejected && original.Profiles[0].MonitorInactivity, "Stale health field guards refuse changes without partial mutation");
        bad = JsonNode.Parse(bytes)!.AsObject(); bad["profiles"]![0]!["changes"]!.AsObject()["AutoStart"] = false; bad["profiles"]![0]!["before"]!.AsObject()["AutoStart"] = true;
        rejected = false; try { LocalHealthTuning.Prepare(original, Encoding.UTF8.GetBytes(bad.ToJsonString())); } catch (InvalidDataException) { rejected = true; }
        check(rejected && original.Profiles[0].AutoStart, "Startup tuning cannot alter launch selections or unsupported fields");
        string root = Path.Combine(Path.GetTempPath(), "PythonMonitor-health-backup-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        string settingsPath = Path.Combine(root, "settings.json"); Files.AtomicJson(settingsPath, original);
        string backup = LocalHealthTuning.PrivateBackup(settingsPath, Path.Combine(root, "private"));
        var rules = new DirectoryInfo(Path.GetDirectoryName(backup)!).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToArray();
        check(File.ReadAllBytes(backup).SequenceEqual(File.ReadAllBytes(settingsPath)) && rules.All(rule => rule.IdentityReference.Value == WindowsIdentity.GetCurrent().User!.Value), "Health tuning backups preserve exact settings bytes with account-only directory access");
        string planPath = Path.Combine(root, "plan.json"); File.WriteAllBytes(planPath, bytes);
        LocalHealthTuning.ApplyToFile(original, settingsPath, planPath, Path.Combine(root, "startup-backups"));
        var saved = JsonSerializer.Deserialize<Settings>(File.ReadAllText(settingsPath))!;
        check(!saved.Profiles[0].MonitorInactivity && saved.AppliedHealthTuning.Count == 1 && Directory.GetFiles(Path.Combine(root, "startup-backups")).Length == 1, "Normal startup persistence applies health rules and records its completed plan hash with a private backup");
        LocalHealthTuning.ApplyToFile(saved, settingsPath, planPath, Path.Combine(root, "startup-backups"));
        check(Directory.GetFiles(Path.Combine(root, "startup-backups")).Length == 1, "Repeated startup does not rewrite settings or create duplicate tuning backups");
    }
}
