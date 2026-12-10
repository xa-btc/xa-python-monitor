using System.Reflection;

namespace PythonMonitor;

internal static class HealthRules
{
    internal static readonly string[] Fields = [nameof(Profile.MonitorInactivity), nameof(Profile.SilenceSeconds), nameof(Profile.StartupGraceSeconds),
        nameof(Profile.ProgressContains), nameof(Profile.ErrorContains), nameof(Profile.ErrorIgnoreContains), nameof(Profile.TransientErrorContains),
        nameof(Profile.ErrorRecoveryContains), nameof(Profile.ErrorGroupContains)];
    private static readonly PropertyInfo[] Properties = Fields.Select(name => typeof(Profile).GetProperty(name)!).ToArray();
    internal static void Copy(Profile source, Profile target) { foreach (var property in Properties) property.SetValue(target, property.GetValue(source)); }
    internal static Profile Snapshot(Profile profile) { var result = new Profile(); Copy(profile, result); return result; }
    internal static void Validate(Profile profile)
    {
        if (profile.SilenceSeconds < 5 || profile.SilenceSeconds > 604800 || profile.StartupGraceSeconds < 0 || profile.StartupGraceSeconds > 604800)
            throw new ArgumentException("Silence must be 5–604800 seconds and grace 0–604800 seconds.");
        if (profile.ProgressContains == null) throw new ArgumentException("Progress text cannot be null.");
        foreach (var list in new[] { profile.ErrorContains, profile.ErrorIgnoreContains, profile.TransientErrorContains, profile.ErrorRecoveryContains, profile.ErrorGroupContains })
            if (list == null || list.Any(value => value == null)) throw new ArgumentException("Error rules must contain strings.");
    }
}
