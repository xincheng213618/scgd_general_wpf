using ColorVision.Engine.Services.Types;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace ColorVision.Engine.Services.PhyCameras.Group
{
    internal static class CalibrationArchivePlanBuilder
    {
        public static CalibrationExportPlan Create(PhyCamera phyCamera)
        {
            Dictionary<string, CalibrationExportFile> files = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, string> sourcesByName = new(StringComparer.OrdinalIgnoreCase);
            List<CalibrationExportText> textEntries = new();
            Dictionary<string, List<ZipCalibrationItem>> index = new();
            List<ZipCalibrationItem> calibrationItems = new();
            Dictionary<int, ZipCalibrationItem> itemsById = new();
            index.Add("Calibration", calibrationItems);

            foreach (var resource in phyCamera.VisualChildren.OfType<CalibrationResource>())
            {
                AddResource(resource);
            }

            foreach (var group in phyCamera.VisualChildren.OfType<GroupResource>())
            {
                List<ZipCalibrationItem> groupItems = new();
                foreach (var resource in group.VisualChildren.OfType<CalibrationResource>())
                {
                    groupItems.Add(AddResource(resource));
                }

                textEntries.Add(new CalibrationExportText(
                    Path.Combine("Calibration", $"{group.Name}.cfg"),
                    JsonConvert.SerializeObject(new { List = groupItems, group.Config }, Formatting.Indented)));
            }

            textEntries.Add(new CalibrationExportText(
                "Calibration.cfg",
                JsonConvert.SerializeObject(index, Formatting.Indented)));
            textEntries.Add(new CalibrationExportText(
                "Camera.cfg",
                JsonConvert.SerializeObject(phyCamera.Config, Formatting.Indented)));

            if (phyCamera.CameraLicenseModel != null)
            {
                textEntries.Add(new CalibrationExportText(
                    $"{phyCamera.Code}.lic",
                    phyCamera.CameraLicenseModel.LicenseValue ?? string.Empty));
            }

            return new CalibrationExportPlan(files.Values.ToArray(), textEntries);

            ZipCalibrationItem AddResource(CalibrationResource resource)
            {
                if (itemsById.TryGetValue(resource.Id, out ZipCalibrationItem? existing))
                    return existing;

                ZipCalibrationItem item = CreateItem(resource);
                string? storedPath = resource.SysResourceModel.Value;
                if (!CalibrationFilePaths.TryResolve(phyCamera, storedPath, out string sourcePath))
                {
                    string fileName = string.IsNullOrWhiteSpace(storedPath) ? item.FileName : storedPath;
                    throw new InvalidDataException(EngineLocalization.Format($"无法解析校正文件路径（{item.CalibrationType}，{item.Title}，资源 {resource.Id}）：{fileName}"));
                }

                ServiceTypes serviceType = (ServiceTypes)resource.SysResourceModel.Type;
                string fileNameForArchive = string.IsNullOrWhiteSpace(item.FileName) ? Path.GetFileName(sourcePath) : item.FileName;
                item.FileName = AddFile(files, sourcesByName, serviceType, sourcePath, fileNameForArchive);
                calibrationItems.Add(item);
                itemsById.Add(resource.Id, item);
                return item;
            }
        }

        private static string AddFile(Dictionary<string, CalibrationExportFile> files, Dictionary<string, string> sourcesByName,
            ServiceTypes serviceType, string sourcePath, string fileName)
        {
            string candidate = fileName;
            int suffix = 1;
            while (true)
            {
                // Restoring a package writes every calibration type to the same camera directory.
                if (!sourcesByName.TryGetValue(candidate, out string? existingSource)
                    || string.Equals(existingSource, sourcePath, StringComparison.OrdinalIgnoreCase))
                {
                    sourcesByName.TryAdd(candidate, sourcePath);
                    string entryPath = Path.Combine("Calibration", serviceType.ToString(), candidate).Replace('\\', '/');
                    files.TryAdd(entryPath, new CalibrationExportFile(sourcePath, entryPath));
                    return candidate;
                }

                suffix++;
                candidate = Path.GetFileNameWithoutExtension(fileName) + "_" + suffix.ToString(CultureInfo.InvariantCulture) + Path.GetExtension(fileName);
            }
        }

        private static ZipCalibrationItem CreateItem(CalibrationResource calibrationResource)
        {
            string? storedName = calibrationResource.SysResourceModel.Value;
            string fileName = calibrationResource.Config.FileName;
            if (!string.IsNullOrWhiteSpace(storedName))
            {
                string storedFileName = Path.GetFileName(storedName);
                if (storedName == storedFileName || Path.IsPathFullyQualified(storedName))
                    fileName = storedFileName;
            }
            return new ZipCalibrationItem
            {
                CalibrationType = ((ServiceTypes)calibrationResource.SysResourceModel.Type).ToCalibrationType(),
                Title = calibrationResource.Config.Title,
                FileName = fileName,
                Gain = calibrationResource.Config.Gain,
                Aperturein = calibrationResource.Config.Aperturein,
                ExpTime = calibrationResource.Config.ExpTime,
                ND = calibrationResource.Config.ND,
                ShotType = calibrationResource.Config.ShotType,
                Focallength = calibrationResource.Config.Focallength,
                GetImgMode = calibrationResource.Config.GetImgMode,
                ImgBpp = calibrationResource.Config.ImgBpp
            };
        }
    }
}
