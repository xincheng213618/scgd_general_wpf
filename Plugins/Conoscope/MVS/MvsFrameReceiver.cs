using ColorVision.ImageEditor.Realtime;
using log4net;
using MvCamCtrl.NET;
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Media;
using static MvCamCtrl.NET.MyCamera;

namespace Conoscope.MVS;

// A receive generation owns its conversion buffer. The SDK frame is released
// only after the presenter has copied the pixels, even on cancellation or error.
internal static class MvsFrameReceiver
{
    private static readonly ILog log = LogManager.GetLogger(typeof(MvsFrameReceiver));

    public static void Run(MyCamera camera, MVSViewWindowConfig config, RealtimeFramePresenter presenter,
        Action frameAccepted, CancellationToken cancellationToken)
    {
        MV_FRAME_OUT stFrameInfo = new();
        MV_PIXEL_CONVERT_PARAM stConvertParam = new() { nRes = new uint[4] };
        IntPtr pImageBuffer = IntPtr.Zero;
        uint currentImageBufferSize = 0;
        int consecutiveReceiveFailures = 0;
        bool receivedFrame = false;
        MvGvspPixelType? lastRejectedFormat = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                int nRet = camera.MV_CC_GetImageBuffer_NET(ref stFrameInfo, 1000);
                if (nRet != MyCamera.MV_OK)
                {
                    if (++consecutiveReceiveFailures == 3 && !cancellationToken.IsCancellationRequested)
                    {
                        log.Warn($"Observation camera GetImageBuffer failed three times (last result 0x{nRet:X8}, received a frame: {receivedFrame})");
                    }
                    continue;
                }

                consecutiveReceiveFailures = 0;
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        continue;
                    }

                    var frame = stFrameInfo.stFrameInfo;
                    if (!receivedFrame)
                    {
                        log.Info($"Observation camera first frame: {frame.nWidth}x{frame.nHeight}, {frame.enPixelType}, {frame.nFrameLen} bytes");
                        receivedFrame = true;
                    }

                    IntPtr renderData = stFrameInfo.pBufAddr;
                    uint renderSize = frame.nFrameLen;
                    if (renderData == IntPtr.Zero || renderSize == 0 || frame.nWidth == 0 || frame.nHeight == 0)
                    {
                        if (lastRejectedFormat != frame.enPixelType)
                        {
                            log.Warn($"Observation camera returned an empty {frame.enPixelType} frame ({frame.nWidth}x{frame.nHeight}, {renderSize} bytes)");
                            lastRejectedFormat = frame.enPixelType;
                        }
                        continue;
                    }

                    PixelFormat? directFormat = MvsPreviewPixelFormat.GetDirectFormat(frame.enPixelType, config.IsCoverBayer);
                    PixelFormat pixelFormat = directFormat ?? PixelFormats.Rgb24;
                    if (directFormat == null)
                    {
                        uint bufferSize = (uint)checked(frame.nWidth * frame.nHeight * 3);
                        if (currentImageBufferSize < bufferSize)
                        {
                            pImageBuffer = pImageBuffer == IntPtr.Zero
                                ? Marshal.AllocHGlobal((int)bufferSize)
                                : Marshal.ReAllocHGlobal(pImageBuffer, (IntPtr)bufferSize);
                            currentImageBufferSize = bufferSize;
                        }

                        stConvertParam.nWidth = frame.nWidth;
                        stConvertParam.nHeight = frame.nHeight;
                        stConvertParam.pSrcData = renderData;
                        stConvertParam.nSrcDataLen = renderSize;
                        stConvertParam.enSrcPixelType = frame.enPixelType;
                        stConvertParam.enDstPixelType = MvGvspPixelType.PixelType_Gvsp_RGB8_Packed;
                        stConvertParam.pDstBuffer = pImageBuffer;
                        stConvertParam.nDstBufferSize = currentImageBufferSize;
                        stConvertParam.nDstLen = 0;

                        int convertResult = camera.MV_CC_ConvertPixelType_NET(ref stConvertParam);
                        if (convertResult != MyCamera.MV_OK || stConvertParam.nDstLen != bufferSize)
                        {
                            if (lastRejectedFormat != frame.enPixelType)
                            {
                                log.Warn($"Observation camera could not convert {frame.enPixelType} to RGB8 (0x{convertResult:X8}, {stConvertParam.nDstLen}/{bufferSize} bytes)");
                                lastRejectedFormat = frame.enPixelType;
                            }
                            continue;
                        }

                        renderData = pImageBuffer;
                        renderSize = stConvertParam.nDstLen;
                    }

                    // Realtime copies the native buffer before returning.
                    int stride = frame.nWidth * (pixelFormat.BitsPerPixel / 8);
                    if (cancellationToken.IsCancellationRequested)
                    {
                        continue;
                    }

#pragma warning disable CA2016 // Use the overload available in older ColorVision hosts.
                    if (presenter.SubmitFrame(renderData, frame.nWidth, frame.nHeight, pixelFormat, stride, checked((int)renderSize)))
#pragma warning restore CA2016
                    {
                        lastRejectedFormat = null;
                        frameAccepted();
                    }
                    else if (lastRejectedFormat != frame.enPixelType)
                    {
                        log.Warn($"Observation camera preview rejected {frame.enPixelType} frame ({frame.nWidth}x{frame.nHeight}, {renderSize} bytes)");
                        lastRejectedFormat = frame.enPixelType;
                    }
                }
                finally
                {
                    camera.MV_CC_FreeImageBuffer_NET(ref stFrameInfo);
                }
            }
        }
        finally
        {
            // 确保线程退出时释放非托管内存，防止内存泄漏
            if (pImageBuffer != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(pImageBuffer);
            }
        }
    }
}
