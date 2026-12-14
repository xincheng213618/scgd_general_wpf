using ColorVision.Engine.Templates.POI;
using Conoscope.Core;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Conoscope.ApplicationServices.FocusPoints;

internal sealed class FocusTemplateChangedException() : InvalidOperationException(Properties.Resources.FocusTemplateChanged);

// Use private catalogue entries. TemplatePoi.Params is shared with other editors and is
// refreshed only after a successful save. Engine owns the target connection and transaction.
internal sealed class FocusPoiTemplateRepository(PoiTemplateStorage storage)
{
    internal IReadOnlyList<PoiParam> Load() => storage.Load();

    internal static void LoadDetails(PoiParam template) => PoiParam.LoadPoiDetailFromDB(template);

    internal static bool CanReplace(PoiParam template, int width, int height) =>
        template.Id is not (-1 or 0) && !template.PoiConfig.IsPoiCIEFile &&
        (template.Width <= 0 || template.Width == width) && (template.Height <= 0 || template.Height == height) &&
        template.PoiPoints.All(point => point.PointType == PoiShape.Circle);

    internal PoiParam Save(PoiParam? target, int width, int height, IReadOnlyList<PoiPoint> circles)
    {
        if (width <= 0 || height <= 0 || circles.Count == 0 || circles.Any(point => point.PointType != PoiShape.Circle))
            throw new ArgumentException(Properties.Resources.MsgDrawFocusPointsFirst);

        if (target != null)
        {
            if (!CanReplace(target, width, height) || !MatchesStoredTemplate(target))
                throw new FocusTemplateChangedException();
        }
        else
        {
            var suffix = DateTime.Now.ToString("yyyyMMddHHmmssfff", CultureInfo.InvariantCulture);
            target = new PoiParam { Id = -1, Name = CompositeFormatCache.Format(Properties.Resources.Conoscope_FocusPointTemplateName, suffix) };
        }

        // Preserve the selected object's storage owner even when the workstation reconnects.
        // Never publish draft points to the selection if the transaction fails.
        var original = (target.Width, target.Height, target.PoiPoints);
        try
        {
            target.Width = width;
            target.Height = height;
            target.PoiPoints = new(circles);
            storage.Save(target);
            return target;
        }
        catch
        {
            (target.Width, target.Height, target.PoiPoints) = original;
            throw;
        }
    }

    private bool MatchesStoredTemplate(PoiParam selected)
    {
        // Another tab or the POI editor may have saved, renamed or reordered this entry.
        var current = storage.Load().FirstOrDefault(template => template.Id == selected.Id);
        if (current == null || current.Name != selected.Name || current.Type != selected.Type ||
            current.Width != selected.Width || current.Height != selected.Height || current.CfgJson != selected.CfgJson ||
            current.LeftTopX != selected.LeftTopX || current.LeftTopY != selected.LeftTopY ||
            current.RightTopX != selected.RightTopX || current.RightTopY != selected.RightTopY ||
            current.LeftBottomX != selected.LeftBottomX || current.LeftBottomY != selected.LeftBottomY ||
            current.RightBottomX != selected.RightBottomX || current.RightBottomY != selected.RightBottomY)
            return false;

        LoadDetails(current);
        return current.PoiPoints.Select(Geometry).SequenceEqual(selected.PoiPoints.Select(Geometry));

        static (string, PoiShape, double, double, double, double) Geometry(PoiPoint point) =>
            (point.Name, point.PointType, point.PixX, point.PixY, point.PixWidth, point.PixHeight);
    }

    internal static void RefreshSharedCatalogue() => new TemplatePoi().Load();
}
