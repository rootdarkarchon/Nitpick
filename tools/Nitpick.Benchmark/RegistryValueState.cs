using Microsoft.Win32;

namespace Nitpick.Benchmark;

/// <summary>One registry value, stored as text so it survives the state file.</summary>
internal sealed record RegistryValueState(string Name, RegistryValueKind Kind, string Data);
