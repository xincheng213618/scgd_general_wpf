#pragma warning disable CA1859
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;

namespace ColorVision.ImageEditor.Cie
{
    public static class CieBackgroundCache
    {
        private const string CacheVersion = "v7";
        private static readonly object SyncRoot = new();
        private static readonly ConditionalWeakTable<CieDiagramProfile, Dictionary<bool, BitmapSource>> MemoryCache = new();

        public static BitmapSource Get(CieDiagramProfile profile, bool dark = false)
        {
            lock (SyncRoot)
            {
                Dictionary<bool, BitmapSource> backgrounds = MemoryCache.GetOrCreateValue(profile);
                if (backgrounds.TryGetValue(dark, out BitmapSource? cached))
                {
                    return cached;
                }

                // Only built-in profiles have a stable identity in the on-disk filenames.
                BitmapSource bitmap = CieDiagramProfiles.IsBuiltIn(profile)
                    ? TryLoadDiskCache(profile, dark) ?? RenderAndSave(profile, dark)
                    : CieBackgroundRenderer.Render(profile, dark);
                backgrounds[dark] = bitmap;
                return bitmap;
            }
        }

        private static BitmapSource? TryLoadDiskCache(CieDiagramProfile profile, bool dark)
        {
            string path = GetCachePath(profile, dark);
            if (!File.Exists(path))
            {
                return null;
            }

            try
            {
                BitmapImage image = new();
                image.BeginInit();
                image.UriSource = new Uri(path, UriKind.Absolute);
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.EndInit();
                image.Freeze();
                return image;
            }
            catch
            {
                return null;
            }
        }

        private static BitmapSource RenderAndSave(CieDiagramProfile profile, bool dark)
        {
            BitmapSource bitmap = CieBackgroundRenderer.Render(profile, dark);

            try
            {
                Directory.CreateDirectory(GetCacheDirectory());
                using FileStream stream = new(GetCachePath(profile, dark), FileMode.Create, FileAccess.Write, FileShare.None);
                PngBitmapEncoder encoder = new();
                encoder.Frames.Add(BitmapFrame.Create(bitmap));
                encoder.Save(stream);
            }
            catch
            {
            }

            return bitmap;
        }

        private static string GetCacheDirectory()
        {
            string localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localApplicationData, "ColorVision", "ImageEditor", "CieCache");
        }

        private static string GetCachePath(CieDiagramProfile profile, bool dark)
        {
            return Path.Combine(GetCacheDirectory(), $"{profile.Kind}_{CacheVersion}_{(dark ? "dark" : "light")}.png");
        }
    }
}
