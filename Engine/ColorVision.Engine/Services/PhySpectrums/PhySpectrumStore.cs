using ColorVision.Database;
using ColorVision.Engine.Services.PhyCameras.Licenses;
using ColorVision.Engine.Services.Types;
using Newtonsoft.Json.Linq;
using SqlSugar;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ColorVision.Engine.Services.PhySpectrums
{
    internal static class PhySpectrumStore
    {
        private static SqlSugarClient OpenDatabase(MySqlConnectedEndpoint? endpoint)
        {
            endpoint ??= WorkstationConfiguration.ConnectedEndpoint;
            if (endpoint == null)
                throw new InvalidOperationException(Properties.Resources.SpectrumDatabaseRequired);
            if (!endpoint.IsCurrent)
                throw new InvalidOperationException(Properties.Resources.SpectrumCatalogSourceChanged);
            return endpoint.CreateDbClient();
        }

        internal static IReadOnlyList<PhySpectrum> Load(bool? useLocal = null, MySqlConnectedEndpoint? endpoint = null,
            string? initialSerial = null, bool hideDeleted = false)
        {
            bool local = useLocal ?? SysResourceDao.Instance.UseLocal;
            using var db = local ? null : OpenDatabase(endpoint);
            var resources = local ? SysResourceDao.Instance.GetLocal()
                : db!.Queryable<SysResourceModel>().Where(r => r.Type == (int)ServiceTypes.PhySpectrums || r.Type == (int)ServiceTypes.Spectrum).ToList();
            var licenses = local ? PhyLicenseDao.Instance.GetLocal()
                : db!.Queryable<LicenseModel>().Where(l => l.LiceType == 1).ToList();
            var configured = new List<string>();
            if (!string.IsNullOrWhiteSpace(initialSerial)) configured.Add(initialSerial);
            foreach (var resource in resources.Where(r => r.Type == (int)ServiceTypes.Spectrum && !r.IsDelete && !string.IsNullOrWhiteSpace(r.Value)))
            {
                // Read only the existing SN field; loading the catalog must not instantiate devices.
                try
                {
                    var sn = JObject.Parse(resource.Value!).GetValue("SN", StringComparison.OrdinalIgnoreCase)?.Value<string>();
                    if (!string.IsNullOrWhiteSpace(sn)) configured.Add(sn);
                }
                catch (Newtonsoft.Json.JsonException) { /* An unrelated malformed device config does not hide other serials. */ }
            }
            var entries = Merge(resources, licenses, configured);
            if (!hideDeleted) return entries;

            var deletedSerials = resources.Where(r => r.Type == (int)ServiceTypes.PhySpectrums && r.IsDelete && !string.IsNullOrWhiteSpace(r.Code))
                .Select(r => r.Code!.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return entries.Where(entry => entry.IsRegistered || !deletedSerials.Contains(entry.SN)).ToArray();
        }

        internal static IReadOnlyList<PhySpectrum> Merge(IEnumerable<SysResourceModel> resources, IEnumerable<LicenseModel> licenses, IEnumerable<string> configured)
        {
            var physical = resources.Where(r => r.Type == (int)ServiceTypes.PhySpectrums && !r.IsDelete && !string.IsNullOrWhiteSpace(r.Code))
                .GroupBy(r => r.Code!.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderBy(r => r.Id).First(), StringComparer.OrdinalIgnoreCase);
            var licenseBySn = licenses.Where(l => l.LiceType == 1 && !string.IsNullOrWhiteSpace(l.MacAddress))
                .GroupBy(l => l.MacAddress!.Trim(), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.OrderByDescending(l => l.Id).First(), StringComparer.OrdinalIgnoreCase);
            return physical.Keys.Concat(licenseBySn.Keys).Concat(configured.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                .Select(sn => new PhySpectrum { SN = sn, ResourceId = physical.GetValueOrDefault(sn)?.Id, License = licenseBySn.GetValueOrDefault(sn) }).ToArray();
        }

        internal static void Register(string sn, bool? useLocal = null, MySqlConnectedEndpoint? endpoint = null)
        {
            sn = NormalizeSerial(sn);
            if (useLocal ?? SysResourceDao.Instance.UseLocal)
            {
                var resource = SysResourceDao.Instance.GetLocal().FirstOrDefault(r => r.Type == (int)ServiceTypes.PhySpectrums
                    && string.Equals(r.Code?.Trim(), sn, StringComparison.OrdinalIgnoreCase));
                resource ??= new SysResourceModel { Code = sn, Name = sn, Type = (int)ServiceTypes.PhySpectrums };
                resource.IsDelete = false;
                SysResourceDao.Instance.Save(resource, local: true);
                return;
            }
            using var db = OpenDatabase(endpoint);
            var existing = db.Queryable<SysResourceModel>().Where(r => r.Type == (int)ServiceTypes.PhySpectrums).ToList()
                .FirstOrDefault(r => string.Equals(r.Code?.Trim(), sn, StringComparison.OrdinalIgnoreCase));
            if (existing != null)
            {
                if (existing.IsDelete)
                    db.Updateable<SysResourceModel>().SetColumns(r => r.IsDelete == false).Where(r => r.Id == existing.Id).ExecuteCommand();
                return;
            }
            db.Insertable(new SysResourceModel { Code = sn, Name = sn, Type = (int)ServiceTypes.PhySpectrums }).ExecuteCommand();
        }

        internal static bool TryDelete(PhySpectrum selection, MySqlConnectedEndpoint? endpoint)
        {
            string sn = selection.SN;
            bool MatchesSerial(SysResourceModel row) => row.Type == (int)ServiceTypes.PhySpectrums
                && string.Equals(row.Code?.Trim(), sn, StringComparison.OrdinalIgnoreCase);
            SysResourceModel DeletedRegistration() => new() { Type = (int)ServiceTypes.PhySpectrums, Code = sn, Name = sn, IsDelete = true };

            if (endpoint == null)
            {
                var resources = SysResourceDao.Instance;
                if (selection.ResourceId == null)
                    return resources.TryInsertLocalResources((rows, insert) =>
                    {
                        var existing = rows.Where(MatchesSerial).ToArray();
                        if (existing.Any(row => !row.IsDelete)) return false;
                        return existing.Length > 0 || insert(DeletedRegistration()) < 0;
                    }, static () => true);

                var active = resources.GetLocal().Where(row => MatchesSerial(row) && !row.IsDelete).ToArray();
                if (!active.Any(row => row.Id == selection.ResourceId)) return false;
                return resources.TryUpdateLocalBatch(active.Select(row => row.Id).ToArray(), row =>
                {
                    if (!MatchesSerial(row) || row.IsDelete) return (false, false);
                    row.IsDelete = true;
                    return (true, true);
                }, static () => true);
            }

            using var db = OpenDatabase(endpoint);
            bool mysql = db.CurrentConnectionConfig.DbType == DbType.MySql;
            if (mysql) db.Ado.BeginTran(System.Data.IsolationLevel.RepeatableRead);
            else db.Ado.BeginTran();
            bool committed = false;
            try
            {
                var query = db.Queryable<SysResourceModel>().Where(row => row.Type == (int)ServiceTypes.PhySpectrums);
                if (mysql) query = query.TranLock(DbLockType.Wait);
                var existing = query.ToList().Where(MatchesSerial).ToArray();
                int[] activeIds = existing.Where(row => !row.IsDelete).Select(row => row.Id).ToArray();
                if (!endpoint.IsCurrent) return false;
                if (selection.ResourceId is int id)
                {
                    if (!activeIds.Contains(id)) return false;
                    if (db.Updateable<SysResourceModel>().SetColumns(row => row.IsDelete == true)
                        .Where(row => activeIds.Contains(row.Id)).ExecuteCommand() != activeIds.Length) return false;
                }
                else
                {
                    if (activeIds.Length > 0) return false;
                    if (existing.Length == 0 && db.Insertable(DeletedRegistration()).ExecuteCommand() != 1) return false;
                }

                if (!endpoint.IsCurrent) return false;
                db.Ado.CommitTran();
                committed = true;
                return true;
            }
            finally
            {
                if (!committed) db.Ado.RollbackTran();
            }
        }

        internal static string NormalizeSerial(string sn)
        {
            sn = sn.Trim();
            if (sn.Length == 0 || sn.Length > 255 || sn.Any(char.IsControl) || sn.IndexOfAny(new[] { '/', '\\' }) >= 0)
                throw new ArgumentException(Properties.Resources.SpectrumInvalidSerial);
            return sn;
        }

        internal static void SaveLicense(LicenseModel license, bool? useLocal = null, MySqlConnectedEndpoint? endpoint = null)
        {
            PhyLicenseDao licenseDao = PhyLicenseDao.Instance;
            bool local = PhyLicenseDao.IsLocalId(license.Id) || (useLocal ?? licenseDao.UseLocal);
            if (local && license.Id > 0) throw new InvalidOperationException("MySQL 未连接，不能修改服务器许可证。");
            using var db = local ? null : OpenDatabase(endpoint);
            var existing = local ? licenseDao.GetLocal().Where(l => string.Equals(l.MacAddress, license.MacAddress, StringComparison.OrdinalIgnoreCase)).ToList()
                : db!.Queryable<LicenseModel>().Where(l => l.MacAddress == license.MacAddress).ToList();
            // Preserve existing IDs and associations. Never overwrite a camera license with the same SN.
            if (existing.Any(l => l.LiceType != 1))
                throw new InvalidOperationException(Properties.Resources.SpectrumLicenseTypeConflict);
            if (existing.Count == 0)
            {
                if (local) licenseDao.Save(license, local: true);
                else db!.Insertable(license).ExecuteCommand();
                return;
            }
            // Legacy databases may have several rows for a serial. Catalogs and device connections
            // can select different rows, so renew every matching spectrum row without deleting associations.
            if (!local) { UpdateLicenseRecords(db!, license); return; }

            bool renewed = licenseDao.TryUpdateLocalBatch(existing.Select(row => row.Id).ToArray(), spectrumLicense =>
            {
                if (spectrumLicense.LiceType != 1 || !string.Equals(spectrumLicense.MacAddress, license.MacAddress, StringComparison.OrdinalIgnoreCase))
                    return (false, false);

                spectrumLicense.LicenseValue = license.LicenseValue;
                spectrumLicense.Model = license.Model;
                spectrumLicense.CusTomerName = license.CusTomerName;
                spectrumLicense.ExpiryDate = license.ExpiryDate;
                return (true, true);
            }, static () => true);
            if (!renewed)
                throw new InvalidOperationException("本地光谱仪许可证记录已变更，请刷新后重试。");
        }

        internal static int UpdateLicenseRecords(ISqlSugarClient db, LicenseModel license) => db.Updateable<LicenseModel>()
            .SetColumns(item => new LicenseModel
            {
                LicenseValue = license.LicenseValue,
                Model = license.Model,
                CusTomerName = license.CusTomerName,
                ExpiryDate = license.ExpiryDate
            })
            .Where(item => item.LiceType == 1 && item.MacAddress == license.MacAddress)
            .ExecuteCommand();

        internal static bool TryRemoveLicense(LicenseModel expected, MySqlConnectedEndpoint? endpoint)
        {
            if (endpoint == null) return PhyLicenseDao.Instance.TryRemoveSpectrumLicense(expected);

            using var db = OpenDatabase(endpoint);
            bool removed = TryRemoveLicenseRecords(db, expected, () => endpoint.IsCurrent);
            if (!removed && !endpoint.IsCurrent)
                throw new InvalidOperationException(Properties.Resources.SpectrumCatalogSourceChanged);
            return removed;
        }

        internal static bool TryRemoveLicenseRecords(ISqlSugarClient db, LicenseModel expected, Func<bool> isCurrent)
        {
            if (expected.Id <= 0 || !isCurrent()) return false;
            var ids = db.Queryable<LicenseModel>().Where(row => row.LiceType == 1)
                .Select(row => new { row.Id, row.MacAddress }).ToList()
                .Where(row => PhyLicenseDao.MatchesSpectrumSerial(row.MacAddress, expected.MacAddress)).Select(row => row.Id).ToArray();
            if (!ids.Contains(expected.Id)) return false;

            // Recheck the displayed license under a write lock before deleting the matching group.
            db.Ado.BeginTran();
            bool committed = false;
            try
            {
                var query = db.Queryable<LicenseModel>().In(ids);
                if (db.CurrentConnectionConfig.DbType == DbType.MySql) query = query.TranLock(DbLockType.Wait);
                var matches = query.ToList().Where(row => PhyLicenseDao.MatchesSpectrumSerial(row, expected.MacAddress)).ToArray();
                if (!matches.Any(row => row.Id == expected.Id && PhyLicenseDao.HasSameLicense(row, expected)) || !isCurrent())
                    return false;

                int[] matchingIds = matches.Select(row => row.Id).ToArray();
                if (db.Deleteable<LicenseModel>().In(matchingIds).Where(row => row.LiceType == 1).ExecuteCommand() != matchingIds.Length
                    || !isCurrent()) return false;
                db.Ado.CommitTran();
                committed = true;
                return true;
            }
            finally
            {
                if (!committed) db.Ado.RollbackTran();
            }
        }
    }
}
