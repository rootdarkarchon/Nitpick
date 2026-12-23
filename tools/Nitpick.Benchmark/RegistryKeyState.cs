using System.Globalization;
using Microsoft.Win32;

namespace Nitpick.Benchmark;

/// <summary>A registry key below HKEY_CURRENT_USER with everything in it, or the fact that it did not exist.</summary>
internal sealed record RegistryKeyState(string Path, bool Exists, List<RegistryValueState> Values, List<RegistryKeyState> Keys)
{
    internal static RegistryKeyState Read(string path)
    {
        using RegistryKey? key = Registry.CurrentUser.OpenSubKey(path);
        if (key is null)
            return new RegistryKeyState(path, false, [], []);

        List<RegistryValueState> values =
        [
            .. key.GetValueNames().Select(name =>
            {
                RegistryValueKind kind = key.GetValueKind(name);
                object value = key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames)!;
                string data = value switch
                {
                    byte[] bytes => Convert.ToBase64String(bytes),
                    string[] lines => string.Join('\0', lines),
                    _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
                };
                return new RegistryValueState(name, kind, data);
            }),
        ];
        return new RegistryKeyState(path, true, values, [.. key.GetSubKeyNames().Select(name => Read($@"{path}\{name}"))]);
    }

    /// <summary>Makes the registry look as when this was read.</summary>
    internal void Restore()
    {
        Registry.CurrentUser.DeleteSubKeyTree(Path, throwOnMissingSubKey: false);
        if (Exists)
            Write();
    }

    /// <summary>Whether the two differ in existence, values, or keys.</summary>
    internal bool DiffersFrom(RegistryKeyState other) =>
        Exists != other.Exists || !Values.SequenceEqual(other.Values) || Keys.Count != other.Keys.Count
        || Keys.Zip(other.Keys).Any(pair => pair.First.DiffersFrom(pair.Second));

    private void Write()
    {
        using (RegistryKey key = Registry.CurrentUser.CreateSubKey(Path))
        {
            foreach (RegistryValueState value in Values)
            {
                object data = value.Kind switch
                {
                    RegistryValueKind.Binary or RegistryValueKind.None => Convert.FromBase64String(value.Data),
                    RegistryValueKind.MultiString => value.Data.Split('\0'),
                    RegistryValueKind.DWord => int.Parse(value.Data, CultureInfo.InvariantCulture),
                    RegistryValueKind.QWord => long.Parse(value.Data, CultureInfo.InvariantCulture),
                    _ => value.Data,
                };
                key.SetValue(value.Name, data, value.Kind);
            }
        }

        foreach (RegistryKeyState child in Keys)
            child.Write();
    }
}
