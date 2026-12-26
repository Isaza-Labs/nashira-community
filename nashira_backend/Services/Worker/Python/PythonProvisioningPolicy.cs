using nashira_backend.Services.Settings;

namespace nashira_backend.Services.Worker.Python;

/// <summary>Whether runtime provisioning may run, and which side decided.</summary>
/// <param name="Enabled">True only when the deployment allows it and no Admin turned it off.</param>
/// <param name="Reason"><c>enabled</c>, <c>deployment_off</c>, <c>settings_not_loaded</c> or <c>admin_off</c>.</param>
public sealed record PythonProvisioningDecision(bool Enabled, string Reason)
{
    public const string ReasonEnabled = "enabled";
    public const string ReasonDeploymentOff = "deployment_off";
    public const string ReasonAdminOff = "admin_off";
    // The deployment allows it but the stored Admin values have not been read yet: an Admin
    // "off" must not be missed in the window between startup and the first settings load.
    public const string ReasonSettingsNotLoaded = "settings_not_loaded";
}

// Whether this server may install packages at runtime: pip installs of approved allowlist
// packages (PythonPackageProvisionerHostedService) and uv builds of Python environments
// (PythonEnvironmentBuilderHostedService). One rule, read by both, so they cannot disagree.
//
// The deployment configuration (appsettings / Python__PackageProvisioningEnabled, which
// docker-compose fills from PYTHON_PACKAGE_PROVISIONING) is the ceiling. The Admin settings
// row can only lower it:
//
//   deployment true,  no stored value   -> enabled
//   deployment true,  stored true       -> enabled
//   deployment true,  stored false      -> disabled (admin_off)
//   deployment true,  stored malformed  -> disabled (admin_off)
//   deployment false, anything stored   -> disabled (deployment_off)
//
// A missing or malformed deployment value is false, and so is a malformed stored value
// (AppSettingsProvider.GetStoredBool), so the rule fails closed. It applies
// in every environment: Development opts in exactly the way Production does. Until the
// stored Admin values have been read once it is off too, so a worker starting before the
// first settings load cannot run past an Admin "off".
//
// The workers evaluate it before every claim and again right after one, before any process
// starts (see DrainAsync and the workers' claim paths), so a configuration reload or an
// Admin change that turns provisioning off stops the next install, not the next sweep.
public static class PythonProvisioningPolicy
{
    public const string Key = "Python:PackageProvisioningEnabled";

    /// <summary>The deployment value: true only when configuration says exactly <c>true</c> (any case, surrounding
    /// whitespace aside). Not bool.TryParse, which also accepts a value padded with NUL characters.</summary>
    public static bool DeploymentAllows(IConfiguration config) =>
        string.Equals(config[Key]?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    public static PythonProvisioningDecision Decide(bool deploymentAllows, bool? storedAdminValue, bool settingsLoaded = true)
    {
        if (!deploymentAllows)
            return new(false, PythonProvisioningDecision.ReasonDeploymentOff);
        if (!settingsLoaded)
            return new(false, PythonProvisioningDecision.ReasonSettingsNotLoaded);
        if (storedAdminValue == false)
            return new(false, PythonProvisioningDecision.ReasonAdminOff);
        return new(true, PythonProvisioningDecision.ReasonEnabled);
    }

    public static PythonProvisioningDecision Decide(IConfiguration config, AppSettingsProvider settings) =>
        Decide(DeploymentAllows(config), settings.GetStoredBool(Key), settings.Loaded);

    /// <summary>
    /// Runs <paramref name="processOne"/> until it reports nothing left to do, checking <paramref name="enabled"/>
    /// before every item, so turning provisioning off stops the next claim rather than the rest of a queue.
    /// Returns how many items were processed.
    /// </summary>
    public static async Task<int> DrainAsync(
        Func<bool> enabled, Func<CancellationToken, Task<bool>> processOne, CancellationToken ct)
    {
        var processed = 0;
        while (!ct.IsCancellationRequested && enabled() && await processOne(ct)) processed++;
        return processed;
    }
}
