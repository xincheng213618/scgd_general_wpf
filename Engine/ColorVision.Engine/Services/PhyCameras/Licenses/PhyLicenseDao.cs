#pragma warning disable CA1822,CS0618
using ColorVision.Common.Utilities;
using ColorVision.Database;
using Newtonsoft.Json;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
namespace ColorVision.Engine.Services.PhyCameras.Licenses
{
    public class ColorVisionLicense
    {
        [JsonProperty("authority_signature")]
        public string AuthoritySignature { get; set; }

        [JsonProperty("device_mode")]
        public string DeviceMode { get; set; }

        [JsonProperty("expiry_date")]
        public string ExpiryDate { get; set; }

        public DateTime ExpiryDateTime => ExpiryDate is string expiry
            ? DateTimeOffset.FromUnixTimeSeconds(long.Parse(expiry, NumberStyles.Integer, CultureInfo.InvariantCulture)).LocalDateTime
            : DateTime.Now;

        [JsonProperty("issue_date")]
        public string IssueDate { get; set; }

        [JsonProperty("issuing_authority")]
        public string IssuingAuthority { get; set; }

        [JsonProperty("licensee")]
        public string Licensee { get; set; }

        [JsonProperty("licensee_signature")]
        public string LicenseeSignature { get; set; }
    }

    [SugarTable("t_scgd_camera_license")]
    public class LicenseModel : ViewEntity
    {
        [SugarColumn(ColumnName ="res_dev_cam_pid")]
        public int? DevCameraId { get; set; }
        [SugarColumn(ColumnName ="res_dev_cali_pid")]
        public int? DevCaliId { get; set; }

        [SugarColumn(ColumnName ="lic_type")]
        public int LiceType { get; set; } = 0;

        [SugarColumn(ColumnName ="value")]
        public string? LicenseValue { get; set; }

        [@SugarColumn(IsIgnore = true)]
        public string? LicenseContent { get => Tool.Base64Decode(LicenseValue?? string.Empty); }
        [@SugarColumn(IsIgnore = true)]
        public ColorVisionLicense ColorVisionLicense { get => JsonConvert.DeserializeObject<ColorVisionLicense>(LicenseContent??string.Empty)?? new ColorVisionLicense(); }
        [SugarColumn(ColumnName ="model")]
        public string? Model { get; set; }
        [SugarColumn(ColumnName ="mac_sn")]
        public string? MacAddress { get; set; }
        [SugarColumn(ColumnName ="expired")]
        public DateTime? ExpiryDate { get; set; } = DateTime.Now;
        [SugarColumn(ColumnName ="customer_name")]
        public string? CusTomerName { get; set; }
        [SugarColumn(ColumnName ="create_date")]
        public DateTime? CreateDate { get; set; } = DateTime.Now;
    }

    public class PhyLicenseDao : LocalConfigurationDao<LicenseModel>
    {
        private const string StoreKind = "device-license";
        public PhyLicenseDao(LocalTemplateStore? store = null, Func<bool>? isConnected = null) : base(StoreKind, store, isConnected) { }
        public static PhyLicenseDao Instance { get; set; } = new PhyLicenseDao();

        internal static LicenseModel? FindUsableCameraLicense(IEnumerable<LicenseModel> licenses, DateTimeOffset now) =>
            OrderUsableCameraLicenses(licenses, now).FirstOrDefault().License;

        internal static IOrderedEnumerable<(LicenseModel License, DateTimeOffset Expiry, string Model)> OrderUsableCameraLicenses(
            IEnumerable<LicenseModel> licenses, DateTimeOffset now) =>
            licenses.Select(license => (License: license,
                    Usable: TryGetUsableCameraLicense(license, now, out var expiry, out var model), Expiry: expiry, Model: model))
                .Where(item => item.Usable).Select(item => (item.License, item.Expiry, item.Model))
                .OrderByDescending(item => item.Expiry)
                .ThenBy(item => item.License.MacAddress, StringComparer.OrdinalIgnoreCase)
                .ThenBy(item => item.License.MacAddress, StringComparer.Ordinal);

        internal static bool TryGetUsableCameraLicense(LicenseModel license, DateTimeOffset now, out DateTimeOffset expiry, out string model)
        {
            expiry = default;
            model = string.Empty;
            return license.LiceType == 0 && !string.IsNullOrWhiteSpace(license.MacAddress)
                && TryGetPayloadExpiry(license, out expiry, out model) && expiry > now;
        }

        internal static bool AreBoundLicensesExpired(ISqlSugarClient db, string serialNumber, DateTimeOffset now)
        {
            // The service looks up licenses by SN. Conflicting historical rows cannot establish which license it rejected.
            var matches = db.Queryable<LicenseModel>().Where(license => license.MacAddress == serialNumber)
                .Select(license => new LicenseModel { LicenseValue = license.LicenseValue }).ToList();
            return matches.Count > 0 && matches.All(license => TryGetPayloadExpiry(license, out var expiry, out _) && expiry <= now);
        }

        private static bool TryGetPayloadExpiry(LicenseModel license, out DateTimeOffset expiry, out string model)
        {
            expiry = default;
            model = string.Empty;
            if (string.IsNullOrWhiteSpace(license.LicenseValue)) return false;
            try
            {
                // Use the actual license payload; the database expiry column can be stale.
                // The native driver remains responsible for signature and hardware authorization checks.
                ColorVisionLicense payload = license.ColorVisionLicense;
                if (string.IsNullOrWhiteSpace(payload.DeviceMode)
                    || !long.TryParse(payload.ExpiryDate, NumberStyles.Integer, CultureInfo.InvariantCulture, out long seconds)) return false;
                expiry = DateTimeOffset.FromUnixTimeSeconds(seconds);
                model = payload.DeviceMode;
                return true;
            }
            catch (Exception ex) when (ex is FormatException or JsonException or ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        public async Task<int> DeleteExpiredAsync(int[] licenseIds, DateTime cutoff)
        {
            int[] remoteIds = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Where(licenseIds, id => id > 0));
            if (remoteIds.Length == 0) return DeleteExpiredLocal(licenseIds, cutoff);

            MySqlConnectedEndpoint? endpoint = WorkstationConfiguration.ConnectedEndpoint;
            if (UseLocal || endpoint is not { IsCurrent: true })
                throw new InvalidOperationException("MySQL 未连接，不能删除服务器许可证。");

            int localDeleted = DeleteExpiredLocal(licenseIds, cutoff);
            return localDeleted + await new LicenseCatalogSource(endpoint).DeleteExpiredAsync(remoteIds, cutoff).ConfigureAwait(false);
        }

        internal bool TryDeleteLocal(int id)
        {
            if (!IsLocalId(id)) return false;
            var document = LocalStore.Find(StoreKind, checked(-1 - id));
            return document != null && LocalStore.TryDelete(StoreKind, document);
        }

        internal bool TryRemoveSpectrumLicense(LicenseModel expected) =>
            TryDeleteLocal(expected.Id, current => MatchesSpectrumSerial(current, expected.MacAddress) && HasSameLicense(current, expected),
                current => MatchesSpectrumSerial(current, expected.MacAddress), static () => true);

        internal static bool MatchesSpectrumSerial(LicenseModel license, string? serial) =>
            license.LiceType == 1 && MatchesSpectrumSerial(license.MacAddress, serial);

        internal static bool MatchesSpectrumSerial(string? candidate, string? serial) =>
            !string.IsNullOrWhiteSpace(serial) && string.Equals(candidate?.Trim(), serial.Trim(), StringComparison.OrdinalIgnoreCase);

        internal static bool HasSameLicense(LicenseModel current, LicenseModel expected) =>
            string.Equals(current.LicenseValue, expected.LicenseValue, StringComparison.Ordinal) && current.ExpiryDate == expected.ExpiryDate;

        internal int DeleteExpiredLocal(int[] licenseIds, DateTime cutoff)
        {
            int deleted = 0;
            foreach (int id in System.Linq.Enumerable.Distinct(licenseIds))
            {
                if (IsLocalId(id) && GetById(id) is LicenseModel model && DeleteUnchanged(model, current => current.ExpiryDate != null && current.ExpiryDate < cutoff)) deleted++;
            }
            return deleted;
        }

        internal static Task<int> DeleteExpiredAsync(ISqlSugarClient db, int[] licenseIds, DateTime cutoff)
        {
            if (licenseIds.Length == 0)
                return Task.FromResult(0);

            // Recheck expiration when deleting: a license may have been renewed since confirmation.
            return db.Deleteable<LicenseModel>()
                .In(licenseIds)
                .Where(x => x.ExpiryDate != null && x.ExpiryDate < cutoff)
                .ExecuteCommandAsync();
        }

        public LicenseModel? GetByMAC(string Code, bool? local = null)
        {
           if (local ?? UseLocal) return System.Linq.Enumerable.FirstOrDefault(GetLocal(), model => string.Equals(model.MacAddress, Code, StringComparison.OrdinalIgnoreCase));
           using var Db = OpenDatabase();
           return GetByMAC(Db, Code);
        }

        internal static LicenseModel? GetByMAC(ISqlSugarClient db, string code) =>
            db.Queryable<LicenseModel>().Where(license => license.MacAddress == code).First();

    }


}
