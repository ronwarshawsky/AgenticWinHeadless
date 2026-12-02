using Microsoft.Win32;

namespace BgDesk;

// Reuse entries left by this host after an interrupted startup; never replace a different command.
internal static class StartupEntries
{
    internal static void Install(RegistryKey environment, RegistryKey run, string command)
    {
        var scriptExists = Exists(environment, Common.LogonScriptValue);
        var runExists = Exists(run, Common.AutostartValue);
        if ((scriptExists && !IsOurs(environment, Common.LogonScriptValue, command)) ||
            (runExists && !IsOurs(run, Common.AutostartValue, command)))
            throw new InvalidOperationException("Existing startup entry found; evaluation will not overwrite it.");

        if (!scriptExists) environment.SetValue(Common.LogonScriptValue, command, RegistryValueKind.String);
        try
        {
            if (!runExists) run.SetValue(Common.AutostartValue, command, RegistryValueKind.String);
        }
        catch
        {
            if (!scriptExists) RemoveIfOurs(environment, Common.LogonScriptValue, command);
            throw;
        }
    }

    internal static void RemoveIfOurs(RegistryKey? key, string name, string command)
    {
        if (key is not null && IsOurs(key, name, command)) key.DeleteValue(name, false);
    }

    static bool Exists(RegistryKey key, string name) =>
        key.GetValueNames().Contains(name, StringComparer.OrdinalIgnoreCase);

    static bool IsOurs(RegistryKey key, string name, string command) =>
        key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string value &&
        string.Equals(value, command, StringComparison.Ordinal);
}
