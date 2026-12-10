using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PythonMonitor;

internal sealed record TuningResult(Settings Settings, int ChangedFields, string Hash, bool AlreadyApplied);

internal static class LocalHealthTuning
{
    internal static TuningResult ApplyToFile(Settings original, string settingsPath, string planPath, string backupDirectory)
    {
        if (new FileInfo(planPath).Length > 65536) throw new InvalidDataException("Local health tuning is limited to 64 KiB.");
        var result = Prepare(original, File.ReadAllBytes(planPath));
        if (result.AlreadyApplied) return result;
        if (File.Exists(settingsPath)) PrivateBackup(settingsPath, backupDirectory);
        Files.AtomicJson(settingsPath, result.Settings);
        return result;
    }

    internal static TuningResult Prepare(Settings original, byte[] planBytes)
    {
        if (planBytes.Length > 65536) throw new InvalidDataException("Local health tuning is limited to 64 KiB.");
        string hash = Convert.ToHexString(SHA256.HashData(planBytes)).ToLowerInvariant();
        if (original.AppliedHealthTuning.Contains(hash)) return new(original, 0, hash, true);
        using var document = JsonDocument.Parse(new System.Text.UTF8Encoding(false, true).GetString(planBytes).TrimStart('\uFEFF'));
        var plan = document.RootElement;
        if (plan.GetProperty("schemaVersion").GetInt32() != 1 || plan.GetProperty("profiles").ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Invalid local health tuning plan.");
        var candidate = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(original))!;
        var defaults = JsonSerializer.SerializeToNode(new Profile())!.AsObject();
        int changed = 0; var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in plan.GetProperty("profiles").EnumerateArray())
        {
            string id = entry.GetProperty("id").GetString()!;
            if (!ids.Add(id)) throw new InvalidDataException("Duplicate local health tuning target.");
            var profile = candidate.Profiles.SingleOrDefault(p => p.Id == id);
            if (profile == null || !string.Equals(profile.Script, entry.GetProperty("script").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A local health tuning target no longer matches the saved profiles.");
            var changes = entry.GetProperty("changes"); var before = entry.GetProperty("before");
            if (changes.ValueKind != JsonValueKind.Object || before.ValueKind != JsonValueKind.Object || before.EnumerateObject().Count() != changes.EnumerateObject().Count())
                throw new InvalidDataException("Health tuning requires a prior value for each changed field.");
            var node = JsonSerializer.SerializeToNode(profile)!.AsObject(); var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in changes.EnumerateObject())
            {
                if (!seen.Add(property.Name) || !HealthRules.Fields.Contains(property.Name) || property.Value.ValueKind == JsonValueKind.Null || !before.TryGetProperty(property.Name, out var previous))
                    throw new InvalidDataException("Local tuning contains an unsupported, duplicate or unguarded field.");
                var next = JsonNode.Parse(property.Value.GetRawText());
                if (JsonNode.DeepEquals(node[property.Name], next)) continue;
                var expected = previous.ValueKind == JsonValueKind.Null ? defaults[property.Name]?.DeepClone() : JsonNode.Parse(previous.GetRawText());
                if (!JsonNode.DeepEquals(node[property.Name], expected)) throw new InvalidDataException($"Health field {property.Name} changed since tuning was prepared; review the local plan.");
                node[property.Name] = next; changed++;
            }
            var tuned = node.Deserialize<Profile>()!; HealthRules.Validate(tuned); HealthRules.Copy(tuned, profile);
        }
        candidate.AppliedHealthTuning = candidate.AppliedHealthTuning.TakeLast(15).Append(hash).ToList();
        return new(candidate, changed, hash, false);
    }

    internal static string PrivateBackup(string settingsPath, string directory)
    {
        var folder = Directory.CreateDirectory(directory); var access = new DirectorySecurity();
        access.SetAccessRuleProtection(true, false);
        access.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(access);
        string path = Path.Combine(directory, $"settings-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json");
        File.Copy(settingsPath, path); return path;
    }
}
