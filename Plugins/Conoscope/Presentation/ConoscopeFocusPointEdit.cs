using ColorVision.Common.MVVM;
using ColorVision.ImageEditor.Draw;
using Conoscope.ApplicationServices.Analysis;
using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.CompilerServices;
using System.Windows;

namespace Conoscope.Presentation;

/// <summary>A polar editing draft with no live document or drawing references.</summary>
public class ConoscopeFocusPointEdit : ViewModelBase
{
    private readonly Point imageCenter;
    private readonly double imageRadius;
    private readonly double pixelsPerDegree;
    private readonly double maxAngle;
    private string name;
    private double azimuthDegrees;
    private double polarDegrees;
    private double distancePixels;
    private double radiusPixels;

    internal ConoscopeFocusPointEdit(DVCircleText circle, Point imageCenter, double imageRadius, double pixelsPerDegree, double maxAngle)
    {
        ArgumentNullException.ThrowIfNull(circle);
        this.imageCenter = imageCenter;
        this.imageRadius = Math.Max(0, imageRadius);
        this.pixelsPerDegree = Math.Max(0, pixelsPerDegree);
        this.maxAngle = Math.Max(0, maxAngle);

        name = ConoscopeFocusPoints.ResolveFocusCircleName(circle);
        var center = circle.Attribute.Center;
        azimuthDegrees = FocusPointMeasurementService.GetFullAzimuthAngle(center, imageCenter);
        polarDegrees = FocusPointMeasurementService.GetPolarRadiusAngle(center, imageCenter, this.imageRadius, this.maxAngle);
        distancePixels = (center - imageCenter).Length;
        radiusPixels = Math.Max(circle.Attribute.Radius, ConoscopeImageHost.MinimumFocusCircleRadius);
    }

    [Display(Name = "Con_FP_Name", GroupName = "Con_Category_FocusPoint", ResourceType = typeof(Properties.Resources))]
    public string Name
    {
        get => name;
        set { if (value != name) SetProperty(ref name, value ?? string.Empty); }
    }

    [Display(Name = "Con_FP_Azimuth", GroupName = "Con_Category_Position", ResourceType = typeof(Properties.Resources))]
    public double AzimuthDegrees
    {
        get => azimuthDegrees;
        set
        {
            if (!IsValid(value)) return;
            double normalized = FocusPointMeasurementService.NormalizeFullAzimuthAngle(value);
            if (!AreClose(azimuthDegrees, normalized)) SetProperty(ref azimuthDegrees, normalized);
        }
    }

    [Display(Name = "Con_FP_Polar", GroupName = "Con_Category_Position", ResourceType = typeof(Properties.Resources))]
    public double PolarDegrees
    {
        get => polarDegrees;
        set
        {
            if (!IsValid(value)) return;
            double clamped = Math.Clamp(value, 0, maxAngle);
            if (AreClose(polarDegrees, clamped)) return;
            polarDegrees = clamped;
            distancePixels = ToPixels(clamped);
            OnPropertyChanged();
            OnPropertyChanged(nameof(DistancePixels));
        }
    }

    [Display(Name = "Con_FP_Distance", GroupName = "Con_Category_Position", ResourceType = typeof(Properties.Resources))]
    public double DistancePixels
    {
        get => distancePixels;
        set
        {
            if (!IsValid(value)) return;
            double clamped = imageRadius > 0 ? Math.Clamp(value, 0, imageRadius) : Math.Max(0, value);
            if (AreClose(distancePixels, clamped)) return;
            distancePixels = clamped;
            polarDegrees = Math.Min(ToDegrees(clamped), maxAngle);
            OnPropertyChanged();
            OnPropertyChanged(nameof(PolarDegrees));
        }
    }

    [Display(Name = "Con_FP_RadiusPx", GroupName = "Con_Category_Size", ResourceType = typeof(Properties.Resources))]
    public double RadiusPixels
    {
        get => radiusPixels;
        set
        {
            if (!IsValid(value)) return;
            double clamped = Math.Max(ConoscopeImageHost.MinimumFocusCircleRadius, imageRadius > 0 ? Math.Min(value, imageRadius) : value);
            if (AreClose(radiusPixels, clamped)) return;
            radiusPixels = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RadiusDegrees));
        }
    }

    [Display(Name = "Con_FP_RadiusDeg", GroupName = "Con_Category_Size", ResourceType = typeof(Properties.Resources))]
    public double RadiusDegrees
    {
        get => ToDegrees(radiusPixels);
        set
        {
            if (!IsValid(value) || AreClose(value, RadiusDegrees)) return;
            RadiusPixels = ToPixels(Math.Clamp(value, 0, maxAngle));
        }
    }

    public void ApplyTo(DVCircleText circle)
    {
        ArgumentNullException.ThrowIfNull(circle);
        var target = circle.Attribute;
        if (name != ConoscopeFocusPoints.ResolveFocusCircleName(circle)) target.Text = name;

        // Radius assigns both axes and triggers a boundary check. A rename or move
        // must keep an imported ellipse, and a combined move must use the new size.
        if (!AreClose(radiusPixels, Math.Max(target.Radius, ConoscopeImageHost.MinimumFocusCircleRadius)))
            target.Radius = radiusPixels;

        var center = FocusPointMeasurementService.CreatePointFromPolar(azimuthDegrees, distancePixels, imageCenter);
        if (!AreClose(target.Center.X, center.X) || !AreClose(target.Center.Y, center.Y))
            target.Center = center;
    }

    private bool IsValid(double value, [CallerMemberName] string property = "")
    {
        if (double.IsFinite(value)) return true;
        OnPropertyChanged(property);
        return false;
    }

    private static bool AreClose(double left, double right) => Math.Abs(left - right) < 0.000001;

    private double ToPixels(double angle) => pixelsPerDegree > double.Epsilon ? angle * pixelsPerDegree
        : maxAngle > double.Epsilon ? angle / maxAngle * imageRadius : 0;

    private double ToDegrees(double pixels) =>
        FocusPointMeasurementService.GetFocusCircleRadiusAngle(pixels, pixelsPerDegree, imageRadius, maxAngle);
}
