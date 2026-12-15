using Newtonsoft.Json;
using System.IO;
using System.Reflection;

namespace ColorVision.UI.Plugins;

internal sealed class PluginDependencyValidator
{
    private readonly Dictionary<string, Version?> _hostAssemblies = new(StringComparer.OrdinalIgnoreCase);

    internal DepsJson? ReadAndValidate(string directory, string dllPath, bool legacy = false)
    {
        string? path = SelectDependencyFile(directory, dllPath);
        if (path == null) return null;
        var deps = JsonConvert.DeserializeObject<DepsJson>(File.ReadAllText(path))
            ?? throw new InvalidDataException($"Invalid dependency metadata: {path}");
        if (legacy) return deps;
        var main = SelectEntry(deps, Path.GetFileName(dllPath));
        if (main.Dependencies is not { Count: > 0 })
            throw new InvalidDataException($"Plugin dependencies are missing from '{path}'.");
        foreach (var (name, value) in main.Dependencies)
        {
            if (!name.StartsWith("ColorVision", StringComparison.OrdinalIgnoreCase)) continue;
            if (!PluginInstallation.IsValidName(name) || !Version.TryParse(value, out Version? required))
                throw new InvalidDataException($"Invalid plugin dependency '{name}' ({value}).");
            if (!_hostAssemblies.TryGetValue(name, out Version? actual))
            {
                string expected = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, name + ".dll");
                if (!File.Exists(expected))
                    throw new FileNotFoundException($"Plugin dependency '{name}' was not found at '{expected}'.", expected);
                actual = AssemblyName.GetAssemblyName(expected).Version;
                _hostAssemblies.Add(name, actual);
            }
            if (actual == null || actual < required)
                throw new InvalidDataException(string.Format(Properties.Resources.DependencyVersionInsufficient, name, required, actual));
        }
        return deps;
    }

    internal static string? SelectDependencyFile(string directory, string dllPath)
    {
        string paired = Path.ChangeExtension(dllPath, ".deps.json");
        if (File.Exists(paired)) return paired;
        string[] files = Directory.GetFiles(directory, "*.deps.json");
        return files.Length switch
        {
            0 => null,
            1 => files[0],
            _ => throw new InvalidDataException($"Multiple dependency files but no matching '{paired}'.")
        };
    }

    internal static DepsTargetEntry SelectEntry(DepsJson deps, string dllName)
    {
        var targets = deps.Targets;
        if (targets == null || targets.Count == 0)
            throw new InvalidDataException($"Dependency target is missing for '{dllName}'.");
        string? runtime = deps.RuntimeTarget?.Name;
        var entries = !string.IsNullOrWhiteSpace(runtime)
            ? targets.GetValueOrDefault(runtime)
            : targets.Count == 1 ? targets.Values.Single() : null;
        if (entries == null || entries.Count == 0)
            throw new InvalidDataException($"Cannot resolve dependency runtime '{runtime}' for '{dllName}'.");

        string assemblyName = Path.GetFileNameWithoutExtension(dllName);
        var matches = entries.Where(pair =>
            string.Equals(pair.Key.Split('/')[0], assemblyName, StringComparison.OrdinalIgnoreCase)
            || pair.Value?.Runtime?.Keys.Any(path => string.Equals(Path.GetFileName(path), dllName,
                StringComparison.OrdinalIgnoreCase)) == true).ToArray();
        if (matches.Length == 1 && matches[0].Value != null) return matches[0].Value;
        if (matches.Length == 0 && entries.Count == 1 && entries.Values.Single() is { } only) return only;
        throw new InvalidDataException($"Cannot uniquely identify the dependency entry for '{dllName}'.");
    }
}
