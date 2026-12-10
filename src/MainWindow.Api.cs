using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;

namespace PythonMonitor;

public sealed partial class MainWindow
{
    private LocalApi? localApi;
    private string apiStatus = "Local API disabled";
    internal LocalApi? Api => localApi;

    internal void EnableLocalApi(string? connectionDirectory = null)
    {
        try
        {
            localApi = new LocalApi((method, path, body, cancellation) => Dispatcher.InvokeAsync(
                () => HandleApi(method, path, body), DispatcherPriority.Normal, cancellation).Task,
                connectionDirectory ?? LocalApi.DefaultConnectionDirectory());
            apiStatus = "Local API ready";
        }
        catch (Exception ex) { apiStatus = "Local API unavailable (" + ex.GetType().Name + ")"; }
        RefreshRows();
    }

    internal void DisableLocalApi() { localApi?.Dispose(); localApi = null; apiStatus = "Local API disabled"; }

    private void ShowApiDetails() => MessageBox.Show(this, localApi == null ? apiStatus :
        $"Local API: {localApi.BaseUrl}/api/v1\n\nConnection file: {localApi.ConnectionPath}\n\nThe private connection file authorizes full control of script profiles and workers. The Python client reads it automatically. Use --no-api when launching to disable the API.",
        "XA Python Monitor local API", MessageBoxButton.OK, MessageBoxImage.Information);

    private void SaveNewProfile(Profile profile)
    {
        RequireEditableOrder(); profile.Validate();
        EnsureUniqueScript(profile);
        var worker = CreateWorker(profile); settings.Profiles.Add(profile);
        try { Save(); } catch { settings.Profiles.Remove(profile); worker.Dispose(); throw; }
        workers.Add(worker); var row = new WorkerRow(worker); rows.Add(row); grid.SelectedItem = row;
    }

    private void SaveUpdatedProfile(Worker worker, Profile profile)
    {
        RequireEditableOrder();
        if (worker.CanStop) throw new InvalidOperationException("Stop this script and cancel its pending recovery before editing.");
        profile.Validate(); EnsureUniqueScript(profile);
        int index = workers.IndexOf(worker); var replacement = CreateWorker(profile); settings.Profiles[index] = profile;
        try { Save(); } catch { settings.Profiles[index] = worker.Profile; replacement.Dispose(); throw; }
        worker.Dispose(); workers[index] = replacement; rows[index] = new WorkerRow(replacement); grid.SelectedItem = rows[index];
    }

    private void DeleteProfile(Worker worker)
    {
        RequireEditableOrder();
        if (worker.CanStop) throw new InvalidOperationException("Stop this script and cancel its pending recovery before removing it.");
        int index = settings.Profiles.IndexOf(worker.Profile); settings.Profiles.RemoveAt(index);
        try { Save(); } catch { settings.Profiles.Insert(index, worker.Profile); throw; }
        workers.RemoveAt(index); rows.RemoveAt(index); worker.Dispose();
    }

    private void EnsureUniqueScript(Profile profile)
    {
        if (settings.Profiles.Any(p => p.Id != profile.Id && string.Equals(Path.GetFullPath(p.Script), Path.GetFullPath(profile.Script), StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("This script already has a profile.");
    }

    private static Profile ReadProfile(JsonElement body, Profile? original = null, bool healthOnly = false)
    {
        if (body.ValueKind != JsonValueKind.Object) throw new ApiException(400, "object_required", "Send a JSON object containing profile fields.");
        var node = JsonSerializer.SerializeToNode(original ?? new Profile(), LocalApi.Json)!.AsObject();
        var supplied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in body.EnumerateObject())
        {
            if (!supplied.Add(property.Name) || property.Name == "id" || !node.ContainsKey(property.Name) ||
                (healthOnly && !HealthRules.Fields.Any(name => char.ToLowerInvariant(name[0]) + name[1..] == property.Name)))
                throw new ApiException(400, "invalid_field", "Unknown, duplicate or read-only profile field. Use camelCase field names; id is assigned by the monitor.");
            if (property.Value.ValueKind == JsonValueKind.Null) throw new ApiException(400, "invalid_field", "Profile fields cannot be null.");
            node[property.Name] = JsonNode.Parse(property.Value.GetRawText());
        }
        var profile = node.Deserialize<Profile>(LocalApi.Json)!;
        if (profile.Arguments.Any(value => value == null) || profile.ErrorContains.Any(value => value == null) ||
            profile.StartupReadyContains.Any(value => value == null) || profile.RedactValues.Any(value => value == null) ||
            profile.ErrorIgnoreContains.Any(value => value == null) || profile.TransientErrorContains.Any(value => value == null) || profile.ErrorRecoveryContains.Any(value => value == null))
            throw new ApiException(400, "invalid_field", "Profile lists must contain strings.");
        if (!healthOnly && string.IsNullOrWhiteSpace(profile.WorkingDirectory)) profile.WorkingDirectory = Path.GetDirectoryName(profile.Script) ?? "";
        if (healthOnly) HealthRules.Validate(profile); else profile.Validate();
        return profile;
    }

    private object ProfileView(Worker worker)
    {
        // Redaction values and the Discord secret are deliberately not returned.
        var profile = JsonSerializer.SerializeToNode(worker.Profile, LocalApi.Json)!.AsObject();
        profile.Remove("redactValues");
        var recovery = worker.Profile.GetRecoveryPolicy(settings.Recovery);
        return new { profile, redactValueCount = worker.Profile.RedactValues.Count, priority = workers.IndexOf(worker) + 1,
            snapshot = worker.GetSnapshot(), canStart = !worker.CanStop && !startup.IsActive, canStop = worker.CanStop,
            effectiveRecovery = recovery with { RestartOnInactivity = recovery.RestartOnInactivity && worker.Profile.MonitorInactivity } };
    }

    private static void ConfirmForcedStop(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("confirm", out var confirm) || confirm.ValueKind != JsonValueKind.True)
            throw new ApiException(400, "confirmation_required", "Forced stop can interrupt writes. Send {\"confirm\":true} explicitly.");
    }

    internal object HandleApi(string method, string path, JsonElement body)
    {
        Dispatcher.VerifyAccess();
        if (quitting) throw new ApiException(503, "stopping", "The monitor is exiting.");
        if (!path.StartsWith("/api/v1/", StringComparison.Ordinal)) throw new ApiException(404, "not_found", "Unknown API route.");
        string[] parts = path[8..].TrimEnd('/').Split('/');
        if (method != "GET" && interactionDepth > 0) throw new ApiException(409, "ui_busy", "Finish the open UI action before changing the monitor through the API.");
        object result;
        if (method == "GET" && parts.SequenceEqual(new[] { "status" }))
            result = new { apiVersion = 1, appVersion = typeof(App).Assembly.GetName().Version?.ToString(), instanceId = localApi?.InstanceId, pid = Environment.ProcessId,
                executable = Environment.ProcessPath, profileCount = workers.Count, runningCount = workers.Count(w => w.IsRunning),
                stoppableCount = workers.Count(w => w.CanStop), startupActive = startup.IsActive, startupStatus = startup.Status,
                issue = monitorIssue, healthTuningStatus, appliedHealthTuningCount = settings.AppliedHealthTuning.Count, shutdownActive = shutdownInProgress };
        else if (method == "GET" && parts.SequenceEqual(new[] { "profiles" })) result = new { profiles = workers.Select(ProfileView).ToArray() };
        else if (method == "GET" && parts.SequenceEqual(new[] { "output", "running" })) result = OutputView.CaptureRunning(workers);
        else if (method == "POST" && parts.SequenceEqual(new[] { "profiles" }))
        {
            var profile = ReadProfile(body); SaveNewProfile(profile); result = ProfileView(workers.Last());
        }
        else if (parts.Length is 2 or 3 && parts[0] == "profiles")
        {
            var worker = workers.FirstOrDefault(w => w.Profile.Id == parts[1]) ?? throw new ApiException(404, "profile_not_found", "No profile has this id.");
            if (parts.Length == 2 && method == "GET") result = ProfileView(worker);
            else if (parts.Length == 2 && method == "PUT")
            {
                SaveUpdatedProfile(worker, ReadProfile(body, worker.Profile)); result = ProfileView(workers.First(w => w.Profile.Id == parts[1]));
            }
            else if (parts.Length == 2 && method == "DELETE") { DeleteProfile(worker); result = new { removed = parts[1] }; }
            else if (parts.Length == 3 && parts[2] == "output" && method == "GET") result = new { id = worker.Profile.Id, output = worker.GetTail() };
            else if (parts.Length == 3 && parts[2] == "health" && method == "PUT")
            {
                SaveHealthRules(worker, ReadProfile(body, worker.Profile, healthOnly: true)); result = ProfileView(worker);
            }
            else if (parts.Length == 3 && parts[2] == "auto-start" && method == "PUT")
            {
                if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != 1 || !body.TryGetProperty("enabled", out var enabled) || enabled.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new ApiException(400, "invalid_field", "Send {\"enabled\":true} or {\"enabled\":false}.");
                SetAutoStart(worker, enabled.GetBoolean()); result = ProfileView(worker);
            }
            else if (parts.Length == 3 && parts[2] == "start" && method == "POST")
            {
                if (startup.IsActive) throw new InvalidOperationException("Cancel the startup sequence before starting an individual script through the API.");
                worker.Start(); result = ProfileView(worker);
            }
            else if (parts.Length == 3 && parts[2] == "stop" && method == "POST")
            {
                ConfirmForcedStop(body); startup.Cancel("Startup sequence canceled by API Stop."); worker.Stop(); result = ProfileView(worker);
            }
            else if (parts.Length == 3 && parts[2] == "move" && method == "POST")
            {
                if (body.ValueKind != JsonValueKind.Object || !body.TryGetProperty("direction", out var direction) || direction.ValueKind != JsonValueKind.String || direction.GetString() is not ("up" or "down"))
                    throw new ApiException(400, "invalid_direction", "direction must be up or down.");
                MoveWorker(worker, direction.GetString() == "up" ? -1 : 1); result = ProfileView(worker);
            }
            else throw new ApiException(404, "not_found", "Unknown profile route or HTTP method.");
        }
        else if (parts.SequenceEqual(new[] { "recovery" }) && method == "GET") result = settings.Recovery.GetPolicy();
        else if (parts.SequenceEqual(new[] { "options" }) && method == "GET") result = JsonSerializer.SerializeToNode(settings.Options, LocalApi.Json)!;
        else if (parts.SequenceEqual(new[] { "options" }) && method == "PUT")
        {
            if (body.ValueKind != JsonValueKind.Object) throw new ApiException(400, "object_required", "Send monitor settings as a JSON object.");
            var node = JsonSerializer.SerializeToNode(settings.Options, LocalApi.Json)!.AsObject();
            var supplied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in body.EnumerateObject())
            {
                if (!supplied.Add(property.Name) || !node.ContainsKey(property.Name) || property.Value.ValueKind == JsonValueKind.Null)
                    throw new ApiException(400, "invalid_field", "Unknown, duplicate or null settings field.");
                node[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
            ApplyMonitorOptions(node.Deserialize<MonitorOptions>(LocalApi.Json)!); result = JsonSerializer.SerializeToNode(settings.Options, LocalApi.Json)!;
        }
        else if (parts.SequenceEqual(new[] { "recovery" }) && method == "PUT")
        {
            RequireEditableOrder();
            if (body.ValueKind != JsonValueKind.Object) throw new ApiException(400, "object_required", "Send all global recovery fields as a JSON object.");
            // Missing properties retain the current policy, including explicit disabled flags.
            var node = JsonSerializer.SerializeToNode(settings.Recovery, LocalApi.Json)!.AsObject();
            var supplied = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in body.EnumerateObject())
            {
                if (!supplied.Add(property.Name) || !node.ContainsKey(property.Name) || property.Value.ValueKind == JsonValueKind.Null)
                    throw new ApiException(400, "invalid_field", "Unknown, duplicate or null recovery field.");
                node[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
            ApplyRecoverySettings(node.Deserialize<RecoverySettings>(LocalApi.Json)!); result = settings.Recovery.GetPolicy();
        }
        else if (parts.Length == 2 && parts[0] == "startup" && parts[1] is ("start" or "auto" or "enabled") && method == "POST") { BeginEnabledStartup(); result = new { active = startup.IsActive, status = startup.Status }; }
        else if (parts.SequenceEqual(new[] { "startup", "ready" }) && method == "POST") { startup.Begin(workers.Where(w => w.Profile.AutoStart).ToArray()); startup.Tick(); result = new { active = startup.IsActive, status = startup.Status }; }
        else if (parts.SequenceEqual(new[] { "startup", "cancel" }) && method == "POST") { startup.Cancel("Canceled by local API."); result = new { active = startup.IsActive, status = startup.Status }; }
        else if (parts.SequenceEqual(new[] { "stop-all" }) && method == "POST")
        {
            ConfirmForcedStop(body); startup.Cancel("Startup sequence canceled by API Stop All.");
            var failures = new List<string>();
            foreach (var worker in workers.AsEnumerable().Reverse()) try { worker.Stop(); } catch (Exception) { failures.Add(worker.Profile.Id); }
            if (failures.Count > 0) throw new ApiException(409, "partial_stop", "Could not stop these profile ids: " + string.Join(", ", failures));
            result = new { stopped = workers.Count, startupActive = false };
        }
        else throw new ApiException(404, "not_found", "Unknown API route or HTTP method.");
        RefreshRows();
        return result;
    }
}
