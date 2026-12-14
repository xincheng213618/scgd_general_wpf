using log4net;
using OpenCvSharp;
using System;
using System.IO;

namespace Conoscope.Core
{
    public sealed class ConoscopeGlobalReferenceStore : IDisposable
    {
        private static readonly ILog log = LogManager.GetLogger(typeof(ConoscopeGlobalReferenceStore));
        private readonly ConoscopeConfig config;
        private readonly string referenceDirectory;
        private readonly Func<Guid> nextGeneration;
        private bool disposed;

        private Mat? colorDifferenceReferenceUMat;
        private Mat? colorDifferenceReferenceVMat;
        private Mat? contrastBlackReferenceYMat;
        private Mat? contrastWhiteReferenceYMat;

        public ConoscopeGlobalReferenceStore(ConoscopeConfig config)
            : this(config, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ColorVision", "Conoscope", "References"))
        {
        }

        internal ConoscopeGlobalReferenceStore(ConoscopeConfig config, string referenceDirectory, Func<Guid>? nextGeneration = null)
        {
            this.config = config;
            this.referenceDirectory = referenceDirectory;
            this.nextGeneration = nextGeneration ?? Guid.NewGuid;
            LoadPersistedReferences();
        }

        public Mat? ColorDifferenceReferenceUMat => colorDifferenceReferenceUMat;
        public Mat? ColorDifferenceReferenceVMat => colorDifferenceReferenceVMat;
        public string? ColorDifferenceReferenceFileName { get; private set; }
        public string? ContrastBlackReferenceFileName { get; private set; }
        public string? ContrastWhiteReferenceFileName { get; private set; }

        public bool HasColorDifferenceReference => colorDifferenceReferenceUMat != null && colorDifferenceReferenceVMat != null
            && colorDifferenceReferenceUMat.Size() == colorDifferenceReferenceVMat.Size();

        public event EventHandler? Changed;

        public bool HasContrastReference(ContrastReferenceKind referenceKind)
        {
            return GetContrastReferenceYMat(referenceKind) != null;
        }

        public Mat? GetContrastReferenceYMat(ContrastReferenceKind referenceKind)
        {
            return referenceKind == ContrastReferenceKind.Black ? contrastBlackReferenceYMat : contrastWhiteReferenceYMat;
        }

        public string? GetContrastReferenceFileName(ContrastReferenceKind referenceKind)
        {
            return referenceKind == ContrastReferenceKind.Black ? ContrastBlackReferenceFileName : ContrastWhiteReferenceFileName;
        }

        public void SaveColorDifferenceReference(Mat uMat, Mat vMat, string? fileName)
        {
            ArgumentNullException.ThrowIfNull(uMat);
            ArgumentNullException.ThrowIfNull(vMat);
            if (uMat.Size() != vMat.Size()) throw new ArgumentException(Properties.Resources.InvalidReferencePlane);
            UpdateColorDifference(uMat, vMat, fileName);
        }

        public void ClearColorDifferenceReference() => UpdateColorDifference(null, null, null);

        private void UpdateColorDifference(Mat? uMat, Mat? vMat, string? fileName)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var candidate = ConoscopeSettingsEdit.CreateCandidate(config);
            using var update = new ConoscopeReferenceUpdate(referenceDirectory, nextGeneration());
            var u = update.Stage("color-difference-u", config.ColorDifferenceReferenceUMatPath, uMat, out string uPath);
            var v = update.Stage("color-difference-v", config.ColorDifferenceReferenceVMatPath, vMat, out string vPath);
            candidate.SetColorDifferenceFiles(uPath, vPath, fileName);
            update.Commit(candidate, () =>
            {
                Replace(ref colorDifferenceReferenceUMat, u);
                Replace(ref colorDifferenceReferenceVMat, v);
                ColorDifferenceReferenceFileName = fileName;
                config.SetColorDifferenceFiles(uPath, vPath, fileName);
            }, NotifyChanged);
        }

        public void SaveContrastReference(ContrastReferenceKind referenceKind, Mat yMat, string? fileName)
        {
            ArgumentNullException.ThrowIfNull(yMat);
            UpdateContrast(referenceKind, yMat, fileName);
        }

        public void ClearContrastReference(ContrastReferenceKind referenceKind) => UpdateContrast(referenceKind, null, null);

        private void UpdateContrast(ContrastReferenceKind kind, Mat? yMat, string? fileName)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bool black = kind == ContrastReferenceKind.Black;
            var candidate = ConoscopeSettingsEdit.CreateCandidate(config);
            using var update = new ConoscopeReferenceUpdate(referenceDirectory, nextGeneration());
            string previous = black ? config.ContrastBlackReferenceYMatPath : config.ContrastWhiteReferenceYMatPath;
            var y = update.Stage(black ? "contrast-black-y" : "contrast-white-y", previous, yMat, out string path);
            candidate.SetContrastFile(kind, path, fileName);
            update.Commit(candidate, () =>
            {
                if (black)
                {
                    Replace(ref contrastBlackReferenceYMat, y);
                    ContrastBlackReferenceFileName = fileName;
                }
                else
                {
                    Replace(ref contrastWhiteReferenceYMat, y);
                    ContrastWhiteReferenceFileName = fileName;
                }
                config.SetContrastFile(kind, path, fileName);
            }, NotifyChanged);
        }

        private static void Replace(ref Mat? current, Mat? next)
        {
            var previous = current;
            current = next;
            previous?.Dispose();
        }

        private void NotifyChanged()
        {
            foreach (EventHandler handler in Changed?.GetInvocationList() ?? [])
            {
                try { handler(this, EventArgs.Empty); }
                catch (Exception ex) { log.Error("刷新 Conoscope 参考图失败", ex); }
            }
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            Changed = null;
            colorDifferenceReferenceUMat?.Dispose();
            colorDifferenceReferenceUMat = null;
            colorDifferenceReferenceVMat?.Dispose();
            colorDifferenceReferenceVMat = null;
            contrastBlackReferenceYMat?.Dispose();
            contrastBlackReferenceYMat = null;
            contrastWhiteReferenceYMat?.Dispose();
            contrastWhiteReferenceYMat = null;
        }

        private void LoadPersistedReferences()
        {
            ColorDifferenceReferenceFileName = string.IsNullOrWhiteSpace(config.ColorDifferenceReferenceDisplayName)
                ? null
                : config.ColorDifferenceReferenceDisplayName;
            ContrastBlackReferenceFileName = string.IsNullOrWhiteSpace(config.ContrastBlackReferenceDisplayName)
                ? null
                : config.ContrastBlackReferenceDisplayName;
            ContrastWhiteReferenceFileName = string.IsNullOrWhiteSpace(config.ContrastWhiteReferenceDisplayName)
                ? null
                : config.ContrastWhiteReferenceDisplayName;

            contrastBlackReferenceYMat = TryLoadMat(config.ContrastBlackReferenceYMatPath, "黑场 Y");
            contrastWhiteReferenceYMat = TryLoadMat(config.ContrastWhiteReferenceYMatPath, "白场 Y");
            var u = ConoscopeReferenceUpdate.Generation("color-difference-u", config.ColorDifferenceReferenceUMatPath);
            var v = ConoscopeReferenceUpdate.Generation("color-difference-v", config.ColorDifferenceReferenceVMatPath);
            if (u.HasValue && v.HasValue && u != v)
            {
                log.Warn("忽略来自不同保存批次的 Conoscope 色差 U/V 参考图");
                ColorDifferenceReferenceFileName = null;
                return;
            }
            colorDifferenceReferenceUMat = TryLoadMat(config.ColorDifferenceReferenceUMatPath, "色差 U");
            colorDifferenceReferenceVMat = TryLoadMat(config.ColorDifferenceReferenceVMatPath, "色差 V");
        }

        private static Mat? TryLoadMat(string filePath, string label)
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;

            try
            {
                return ConoscopeReferenceMatSerializer.Load(filePath);
            }
            catch (Exception ex)
            {
                log.Warn($"加载 {label} 参考矩阵失败: {ex.Message}", ex);
                return null;
            }
        }
    }
}
