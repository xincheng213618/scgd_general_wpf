using Conoscope.Analysis;
using System;
using System.Collections.Generic;

namespace Conoscope.ApplicationServices.Analysis
{
    public enum CaptureSlot
    {
        GamutRed,
        GamutGreen,
        GamutBlue,
        ContrastWhite,
        ContrastBlack,
    }

    /// <summary>
    /// Holds the five analysis snapshots for the current window and coordinates
    /// calculations. Pixel math remains in <see cref="ConoscopeAnalysis"/>.
    /// </summary>
    public sealed class ConoscopeAnalysisSession
    {
        private readonly Dictionary<CaptureSlot, MeasurementCapture> captures = new();

        public MeasurementCapture? GamutRedCapture => captures.GetValueOrDefault(CaptureSlot.GamutRed);
        public MeasurementCapture? GamutGreenCapture => captures.GetValueOrDefault(CaptureSlot.GamutGreen);
        public MeasurementCapture? GamutBlueCapture => captures.GetValueOrDefault(CaptureSlot.GamutBlue);
        public MeasurementCapture? ContrastWhiteCapture => captures.GetValueOrDefault(CaptureSlot.ContrastWhite);
        public MeasurementCapture? ContrastBlackCapture => captures.GetValueOrDefault(CaptureSlot.ContrastBlack);

        public bool HasAnyGamutCapture => GamutRedCapture != null || GamutGreenCapture != null || GamutBlueCapture != null;
        public bool HasAnyContrastCapture => ContrastWhiteCapture != null || ContrastBlackCapture != null;
        public bool CanComputeContrast => ContrastWhiteCapture != null && ContrastBlackCapture != null;

        public bool CanComputeGamut(ColorGamutStandard? standard)
        {
            return GamutRedCapture != null
                && GamutGreenCapture != null
                && GamutBlueCapture != null
                && standard != null;
        }

        public void RecordCapture(CaptureSlot slot, MeasurementCapture capture)
        {
            if (Enum.IsDefined(slot)) captures[slot] = capture;
        }

        internal string DescribeRecordFailure(CaptureSlot slot, string reason)
        {
            var previous = captures.GetValueOrDefault(slot);
            return previous == null ? reason : reason + Environment.NewLine
                + Core.CompositeFormatCache.Format(Properties.Resources.MsgSlotNotUpdated, previous.SlotName, previous.SourceLabel);
        }

        public void ClearGamut()
        {
            captures.Remove(CaptureSlot.GamutRed);
            captures.Remove(CaptureSlot.GamutGreen);
            captures.Remove(CaptureSlot.GamutBlue);
        }

        public void ClearContrast()
        {
            captures.Remove(CaptureSlot.ContrastWhite);
            captures.Remove(CaptureSlot.ContrastBlack);
        }

        public (ColorGamutComputationResult? Result, string? Error) ComputeGamut(ColorGamutStandard? standard)
        {
            if (GamutRedCapture == null || GamutGreenCapture == null || GamutBlueCapture == null)
            {
                return (null, Properties.Resources.MsgNeedRGBData);
            }

            if (standard == null)
            {
                return (null, Properties.Resources.MsgSelectGamutStandard);
            }

            try
            {
                return (ConoscopeAnalysis.CalculateColorGamut(GamutRedCapture, GamutGreenCapture, GamutBlueCapture, standard), null);
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
            }
        }

        public (ContrastComputationResult? Result, string? Error) ComputeContrast()
        {
            if (ContrastWhiteCapture == null || ContrastBlackCapture == null)
            {
                return (null, Properties.Resources.MsgNeedWhiteBlackData);
            }

            try
            {
                return (ConoscopeAnalysis.CalculateContrast(ContrastWhiteCapture, ContrastBlackCapture), null);
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
            }
        }
    }
}
