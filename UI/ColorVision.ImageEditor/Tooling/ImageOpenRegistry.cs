using ColorVision.ImageEditor.Abstractions;
using log4net;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Reflection;

namespace ColorVision.ImageEditor.Tooling;

internal static class ImageOpenRegistry
{
    private static readonly ILog Log = LogManager.GetLogger(typeof(ImageOpenRegistry));

    internal static Dictionary<string, IImageOpen> Create(IEnumerable<Type> types, EditorContext context)
    {
        var candidates = new Dictionary<string, List<Type>>(StringComparer.OrdinalIgnoreCase);
        // The host registers built-ins before plugins. Standalone views can discover the editor
        // library later, so explicitly give its standard decoders first choice.
        foreach (Type type in types.OrderByDescending(type => type.Assembly == typeof(ImageOpenRegistry).Assembly))
        {
            try
            {
                var declaration = type.GetCustomAttribute<FileExtensionAttribute>(inherit: false);
                if (declaration == null) continue;

                foreach (string value in declaration.Extensions)
                {
                    string extension = value.Trim().ToLowerInvariant();
                    if (extension.Length < 2 || extension[0] != '.' || extension.AsSpan(1).ContainsAny('.', '/', '\\'))
                    {
                        Log.Warn($"Invalid extension '{value}' on image opener '{type.FullName}'.");
                        continue;
                    }

                    if (!candidates.TryGetValue(extension, out var group))
                        candidates.Add(extension, group = []);
                    if (!group.Contains(type))
                        group.Add(type);
                }
            }
            catch (Exception ex)
            {
                Log.Warn($"Cannot read file extensions on image opener '{type.FullName}'.", ex);
            }
        }

        // Each format owns a context-bound instance. Never construct a losing candidate, and
        // let another provider serve the format if a higher-priority constructor fails.
        var result = new Dictionary<string, IImageOpen>(StringComparer.OrdinalIgnoreCase);
        foreach (var (extension, group) in candidates)
        {
            foreach (Type type in group)
            {
                try
                {
                    var opener = (IImageOpen)Activator.CreateInstance(type, context)!;
                    result.Add(extension, opener);
                    if (group.Count > 1)
                        Log.Warn($"Image format '{extension}' uses '{type.FullName}' among: {string.Join(", ", group.Select(t => t.FullName))}.");
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warn($"Cannot create image opener '{type.FullName}' for '{extension}'.", ex);
                }
            }
        }

        return result;
    }
}
