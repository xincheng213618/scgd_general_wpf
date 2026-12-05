using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32;

namespace ColorVisionServiceHost;

internal static class CvRawSystemIntegration
{
    private const string HandlerResource = "ColorVision.SystemIntegrations.CvRaw.Handler";
    private const string SchemaResource = "ColorVision.SystemIntegrations.CvRaw.Schema";
    private const string HandlerFile = "ColorVision.CvRawPropertyHandler.dll";
    private const string SchemaFile = "ColorVision.CvRaw.propdesc";
    // The MSI registrar shares this receipt and lock. Advance the revision only for a changed system component.
    private const string InstallationLockFile = ".cvraw-install.lock";
    private const string UpdateReceiptKey = @"SOFTWARE\ColorVision\SystemIntegrationUpdates";
    private const string UpdateReceiptName = "CvRawPropertyHandler";
    private const int ComponentRevision = 1;
    private const int PartialSchemaRegistration = 0x000401A0;
    private const string Clsid = "{6A30D11B-E95E-49D3-B47E-C871350A7A49}";
    private const string Description = "ColorVision CVRaw Property Handler";
    private const string ProviderKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\PropertySystem\PropertyHandlers\.cvraw";
    private const string AssociationKey = @"SOFTWARE\Classes\SystemFileAssociations\.cvraw";
    private const string ApprovedKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";
    private const string ClassKey = @"SOFTWARE\Classes\CLSID\" + Clsid;
    // Keep in sync with the full installer registration.
    private const string FullDetails = "prop:System.PropGroup.Origin;System.Photo.DateTaken;ColorVision.CvRaw.CalibrationTemplate;System.PropGroup.Image;System.Image.Dimensions;System.Image.HorizontalSize;System.Image.VerticalSize;System.Image.BitDepth;ColorVision.CvRaw.ChannelCount;ColorVision.CvRaw.BitsPerChannel;ColorVision.CvRaw.CaptureChannelOrder;ColorVision.CvRaw.SensorRoi;ColorVision.CvRaw.OpticalCenter;ColorVision.CvRaw.FormatVersion;System.PropGroup.Camera;System.Photo.CameraManufacturer;System.Photo.CameraModel;System.Photo.CameraSerialNumber;ColorVision.CvRaw.CameraMode;ColorVision.CvRaw.CaptureDeviceName;System.Photo.ExposureTime;ColorVision.CvRaw.ExposureByChannel;ColorVision.CvRaw.Gain;ColorVision.CvRaw.NdPosition;ColorVision.CvRaw.AverageFrameCount;System.PropGroup.FileSystem;System.ItemNameDisplay;System.ItemType;System.ItemFolderPathDisplay;System.Size;System.DateCreated;System.DateModified;System.FileAttributes;System.FileOwner;System.ComputerName";
    private const string PreviewDetails = "prop:System.Image.Dimensions;*System.Photo.DateTaken;*System.Photo.CameraModel;ColorVision.CvRaw.ChannelCount;ColorVision.CvRaw.BitsPerChannel;*ColorVision.CvRaw.CaptureChannelOrder;*ColorVision.CvRaw.ExposureByChannel;*ColorVision.CvRaw.Gain;*ColorVision.CvRaw.NdPosition;*ColorVision.CvRaw.AverageFrameCount";
    private static readonly Guid HandlerClsid = new(Clsid);
    private static readonly Guid SchemaFormat = new("{4B23A2EC-5880-4BD5-A879-208082FA650D}");
    private const FileSystemRights GenericWriteOrAll = (FileSystemRights)0x50000000;
    private const FileSystemRights ChangeDirectoryIdentity = FileSystemRights.DeleteSubdirectoriesAndFiles
        | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership | GenericWriteOrAll;
    private const FileSystemRights ChangeComponent = ChangeDirectoryIdentity | FileSystemRights.Delete
        | FileSystemRights.WriteData | FileSystemRights.AppendData | FileSystemRights.WriteAttributes | FileSystemRights.WriteExtendedAttributes;
    private const string TrustedInstallerSid = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    internal static void Apply()
    {
        using RegistryKey machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        if (ReadAppliedRevision(machine) >= ComponentRevision) return;

        Assembly assembly = typeof(CvRawSystemIntegration).Assembly;
        using Stream? handlerAsset = assembly.GetManifestResourceStream(HandlerResource);
        using Stream? schemaAsset = assembly.GetManifestResourceStream(SchemaResource);
        if (handlerAsset == null && schemaAsset == null) return;
        if (handlerAsset == null || schemaAsset == null)
            throw new InvalidOperationException("The embedded CVRAW component is incomplete.");

        IReadOnlyList<string> installations = InstalledColorVisionLocator.FindExecutablePaths();
        if (installations.Count == 0) return;

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!Path.IsPathFullyQualified(programFiles) || programFiles.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidOperationException("Unable to resolve the local Program Files directory for CVRAW.");

        string componentRoot = Path.Combine(programFiles, "ColorVision System Components");
        string componentDirectory = Path.Combine(componentRoot, "CvRaw");
        foreach (string installation in installations)
        {
            string applicationDirectory = Path.GetDirectoryName(installation)!;
            if (IsSameOrBelow(applicationDirectory, componentRoot) || IsSameOrBelow(componentRoot, applicationDirectory))
                throw new InvalidOperationException("The installed application directory overlaps the protected CVRAW component directory.");
        }

        if (HasThirdPartyHandler(machine)) return;

        EnsureDirectoryIsProtected(new DirectoryInfo(programFiles), ChangeComponent, includeInheritOnly: true);
        for (DirectoryInfo? parent = Directory.GetParent(programFiles); parent != null; parent = parent.Parent)
        {
            FileSystemRights rights = ChangeDirectoryIdentity;
            if (parent.Parent != null) rights |= FileSystemRights.Delete;
            EnsureDirectoryIsProtected(parent, rights, includeInheritOnly: false);
        }
        EnsureDirectoryIsProtected(Directory.CreateDirectory(componentRoot), ChangeComponent, includeInheritOnly: true);
        EnsureDirectoryIsProtected(Directory.CreateDirectory(componentDirectory), ChangeComponent, includeInheritOnly: true);

        using FileStream? installationLock = TryLockInstallation(componentDirectory);
        if (installationLock == null) return;

        if (ApplyRevision(ReadAppliedRevision(machine),
            () => !HasThirdPartyHandler(machine) && ApplyComponent(machine, componentDirectory, handlerAsset, schemaAsset),
            revision => WriteReceipt(machine, revision)))
        {
            ServiceHostLog.Write($"CVRAW system integration revision {ComponentRevision} applied. Directory='{componentDirectory}'.");
        }
    }

    internal static bool ApplyRevision(uint installedRevision, Func<bool> apply, Action<int> commit)
    {
        if (installedRevision >= ComponentRevision || !apply()) return false;
        commit(ComponentRevision);
        return true;
    }

    private static bool ApplyComponent(RegistryKey machine, string componentDirectory, Stream handlerAsset, Stream schemaAsset)
    {
        using var apartment = new ComApartment();
        (string Name, uint Id)[] expectedProperties = ReadExpectedProperties(schemaAsset);
        using var handler = new ComponentFile(Path.Combine(componentDirectory, HandlerFile), handlerAsset);
        using var schema = new ComponentFile(Path.Combine(componentDirectory, SchemaFile), schemaAsset);
        bool SchemaIsVisible() => expectedProperties.All(property => HasSchemaProperty(property.Name, property.Id));
        bool hadSchema = expectedProperties.Any(property => HasSchemaProperty(property.Name, property.Id));
        bool refreshSchema = schema.Changed || !SchemaIsVisible();
        bool removedSchema = false;
        bool attemptedRegistration = false;
        try
        {
            handler.Replace();
            if (schema.Changed && hadSchema && File.Exists(schema.Path))
            {
                CheckSchemaResult(PSUnregisterPropertySchema(schema.Path), "unregister the old CVRAW schema");
                removedSchema = true;
            }
            schema.Replace();
            if (refreshSchema)
            {
                attemptedRegistration = true;
                int result = PSRegisterPropertySchema(schema.Path);
                if (!IsSchemaRegistrationComplete(result, SchemaIsVisible))
                {
                    if (result == PartialSchemaRegistration && !removedSchema)
                    {
                        // Windows can report a partial result for other registered schemas. Keep our files in place
                        // so a later service start can check the properties after the system cache has refreshed.
                        handler.Commit();
                        schema.Commit();
                        ServiceHostLog.Write("CVRAW schema registration returned 0x000401A0. Some CVRAW properties are still unavailable; no completion receipt was written.");
                        return false;
                    }
                    CheckSchemaResult(result, "register the CVRAW schema");
                }
            }
            handler.Commit();
            schema.Commit();
        }
        catch (Exception error)
        {
            try
            {
                if (attemptedRegistration && (removedSchema || !hadSchema))
                    _ = PSUnregisterPropertySchema(schema.Path);
                schema.RollBack();
                if (removedSchema)
                    CheckSchemaResult(PSRegisterPropertySchema(schema.Path), "restore the previous CVRAW schema");
            }
            catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw new AggregateException("Could not restore the previous CVRAW component.", error, recoveryError);
            }
            finally
            {
                handler.RollBack();
            }
            throw;
        }

        // Recheck before touching the association in case another install registered a handler while files were staged.
        if (HasThirdPartyHandler(machine)) return false;
        SetText(machine, ClassKey, "", Description);
        SetText(machine, ClassKey + @"\InprocServer32", "", handler.Path);
        SetText(machine, ClassKey + @"\InprocServer32", "ThreadingModel", "Both");
        SetText(machine, AssociationKey, "FullDetails", FullDetails);
        SetText(machine, AssociationKey, "PreviewDetails", PreviewDetails);
        SetText(machine, ApprovedKey, Clsid, Description);
        SetText(machine, ProviderKey, "", Clsid);
        return true;
    }

    internal static bool IsSchemaRegistrationComplete(int result, Func<bool> propertiesAvailable)
        => result == 0 || (result == PartialSchemaRegistration && propertiesAvailable());

    private static (string Name, uint Id)[] ReadExpectedProperties(Stream schemaAsset)
    {
        XNamespace ns = "http://schemas.microsoft.com/windows/2006/propertydescription";
        (string Name, uint Id)[] properties = XDocument.Load(schemaAsset).Descendants(ns + "propertyDescription")
            .Select(property => ((string)property.Attribute("name")!, (uint)property.Attribute("propID")!)).ToArray();
        schemaAsset.Position = 0;
        if (properties.Length == 0)
            throw new InvalidDataException("The embedded CVRAW schema does not define properties.");
        return properties;
    }

    private static uint ReadAppliedRevision(RegistryKey machine)
    {
        using RegistryKey? receipt = machine.OpenSubKey(UpdateReceiptKey);
        return ReadReceiptValue(receipt);
    }

    private static uint ReadReceiptValue(RegistryKey? receipt)
        => receipt?.GetValue(UpdateReceiptName) is int revision ? unchecked((uint)revision) : 0;

    private static void WriteReceipt(RegistryKey machine, int revision)
    {
        using RegistryKey receipt = machine.CreateSubKey(UpdateReceiptKey);
        if (ReadReceiptValue(receipt) < unchecked((uint)revision))
            receipt.SetValue(UpdateReceiptName, revision, RegistryValueKind.DWord);
    }

    private static FileStream? TryLockInstallation(string componentDirectory)
    {
        string path = Path.Combine(componentDirectory, InstallationLockFile);
        try
        {
            if (File.Exists(path)) EnsureFileIsProtected(path);
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33)
        {
            // MSI or another service instance is installing. An unrecorded revision is retried at service startup.
            return null;
        }
    }

    private static bool IsSameOrBelow(string path, string parent)
    {
        string relative = Path.GetRelativePath(parent, path);
        return !Path.IsPathRooted(relative) && relative != ".."
            && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static bool HasThirdPartyHandler(RegistryKey machine)
    {
        using RegistryKey? key = machine.OpenSubKey(ProviderKey);
        object? value = key?.GetValue("", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        return value != null && value is not "" && (value is not string text || !Guid.TryParse(text, out Guid id) || id != HandlerClsid);
    }

    private static void SetText(RegistryKey machine, string path, string name, string value)
    {
        using RegistryKey key = machine.CreateSubKey(path);
        if (!string.Equals(key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string, value, StringComparison.Ordinal))
            key.SetValue(name, value, RegistryValueKind.String);
    }

    private static void EnsureDirectoryIsProtected(DirectoryInfo directory, FileSystemRights forbiddenRights, bool includeInheritOnly)
    {
        EnsureNotReparsePoint(directory);
        EnsureProtectedAccess(directory.FullName, directory.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access),
            forbiddenRights, includeInheritOnly);
    }

    private static void EnsureFileIsProtected(string path)
    {
        FileInfo file = new(path);
        EnsureNotReparsePoint(file);
        EnsureProtectedAccess(path, file.GetAccessControl(AccessControlSections.Owner | AccessControlSections.Access), ChangeComponent, includeInheritOnly: true);
    }

    private static void EnsureNotReparsePoint(FileSystemInfo entry)
    {
        if ((File.GetAttributes(entry.FullName) & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"The protected CVRAW location contains a reparse point: '{entry.FullName}'.");
    }

    private static void EnsureProtectedAccess(string path, FileSystemSecurity security, FileSystemRights forbiddenRights, bool includeInheritOnly)
    {
        if (security.GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner || !IsTrustedOwner(owner))
            throw new UnauthorizedAccessException($"The protected CVRAW location has an unexpected owner: '{path}'.");

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType != AccessControlType.Allow || (rule.FileSystemRights & forbiddenRights) == 0) continue;
            bool inheritOnly = (rule.PropagationFlags & PropagationFlags.InheritOnly) != 0;
            var sid = (SecurityIdentifier)rule.IdentityReference;
            if (inheritOnly && (!includeInheritOnly || sid.IsWellKnown(WellKnownSidType.CreatorOwnerSid))) continue;
            if (!IsTrustedOwner(sid))
                throw new UnauthorizedAccessException($"The protected CVRAW location grants unexpected write access: '{path}'.");
        }
    }

    private static bool IsTrustedOwner(SecurityIdentifier sid)
        => sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
            || string.Equals(sid.Value, TrustedInstallerSid, StringComparison.Ordinal);

    private static bool HasSchemaProperty(string canonicalName, uint id)
        => PSGetPropertyKeyFromName(canonicalName, out PropertyKey key) == 0 && key.Format == SchemaFormat && key.Id == id;

    private static void CheckSchemaResult(int result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"Could not {operation} (HRESULT 0x{result:X8}).");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PSRegisterPropertySchema(string path);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PSUnregisterPropertySchema(string path);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int PSGetPropertyKeyFromName(string canonicalName, out PropertyKey key);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int CoInitializeEx(IntPtr reserved, uint mode);

    [DllImport("ole32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void CoUninitialize();

    private sealed class ComApartment : IDisposable
    {
        private const int RpcChangedMode = unchecked((int)0x80010106);
        private readonly bool _ownsInitialization;

        public ComApartment()
        {
            int result = CoInitializeEx(IntPtr.Zero, 0);
            if (result < 0 && result != RpcChangedMode) Marshal.ThrowExceptionForHR(result);
            _ownsInitialization = result >= 0;
        }

        public void Dispose()
        {
            if (_ownsInitialization) CoUninitialize();
        }
    }

    private sealed class ComponentFile : IDisposable
    {
        private readonly string _backup;
        private readonly string? _staged;
        private bool _movedOldFile;
        private bool _movedNewFile;

        public ComponentFile(string path, Stream asset)
        {
            Path = path;
            _backup = path + ".previous";
            if (ExistsAndIsProtected(_backup))
            {
                if (ExistsAndIsProtected(path)) TryDelete(_backup);
                else MoveWithRetry(_backup, path);
            }

            if (ExistsAndIsProtected(path))
            {
                using FileStream current = File.OpenRead(path);
                if (SHA256.HashData(current).AsSpan().SequenceEqual(SHA256.HashData(asset))) return;
                asset.Position = 0;
            }

            string staged = path + "." + Guid.NewGuid().ToString("N") + ".new";
            try
            {
                using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    asset.CopyTo(output);
                    output.Flush(flushToDisk: true);
                }
                EnsureFileIsProtected(staged);
                _staged = staged;
            }
            catch
            {
                TryDelete(staged);
                throw;
            }
        }

        public string Path { get; }
        public bool Changed => _staged != null;

        public void Replace()
        {
            if (_staged == null) return;
            if (ExistsAndIsProtected(Path))
            {
                MoveWithRetry(Path, _backup);
                _movedOldFile = true;
            }
            MoveWithRetry(_staged, Path);
            _movedNewFile = true;
        }

        public void RollBack()
        {
            if (_movedNewFile)
            {
                MoveWithRetry(Path, _staged!);
                _movedNewFile = false;
            }
            if (_movedOldFile)
            {
                MoveWithRetry(_backup, Path);
                _movedOldFile = false;
            }
        }

        public void Commit()
        {
            if (_movedOldFile) TryDelete(_backup);
            _movedOldFile = false;
            _movedNewFile = false;
        }

        public void Dispose()
        {
            if (_staged != null) TryDelete(_staged);
        }

        private static bool ExistsAndIsProtected(string path)
        {
            try { EnsureFileIsProtected(path); return true; }
            catch (FileNotFoundException) { return false; }
        }

        private static void MoveWithRetry(string source, string destination)
        {
            for (int attempt = 0; ; attempt++)
            {
                try { File.Move(source, destination); return; }
                catch (IOException ex) when (attempt < 2 && (ex.HResult & 0xffff) is 32 or 33)
                {
                    Thread.Sleep(150);
                }
            }
        }

        private static void TryDelete(string path)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ServiceHostLog.Write($"CVRAW component kept a file pending cleanup: '{path}': {ex.Message}");
            }
        }
    }
}
