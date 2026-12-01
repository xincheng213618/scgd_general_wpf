#pragma once

#include <opencv2/core.hpp>
#include <cuda_runtime.h>
#include <cstring>
#include <limits>
#include <stdexcept>
#include <vector>
#include "fusion_options.h"
#include "cudamath.h"

namespace fusion_cuda {
inline void check(cudaError_t error) {
    if (error != cudaSuccess) throw std::runtime_error(cudaGetErrorString(error));
}

// Per-call ownership: no shared workspace or default-stream dependencies.
struct Resources {
    cudaStream_t stream = nullptr;
    cudaEvent_t copied[2] = {};
    unsigned char* pinned[2] = {};
    unsigned char *images = nullptr, *output = nullptr;
    float *focus = nullptr, *scratch = nullptr;
    ~Resources() {
        if (stream) cudaStreamSynchronize(stream);
        for (int i = 0; i < 2; ++i) {
            if (copied[i]) cudaEventDestroy(copied[i]);
            if (pinned[i]) cudaFreeHost(pinned[i]);
        }
        if (images) cudaFree(images);
        if (output) cudaFree(output);
        if (focus) cudaFree(focus);
        if (scratch) cudaFree(scratch);
        if (stream) cudaStreamDestroy(stream);
    }
};

inline bool tiled_box_window(int window) {
    return window == 3 || window == 5;
}

template<int Transform>
void compute_box(const float* source, float* temporary, float* destination,
    int width, int height, int window, dim3 grid, dim3 block, cudaStream_t stream,
    float alpha = 0.2f, float threshold = 13.0f) {
    if (window == 5) {
        fusion_box_tile<5, Transform><<<grid, block, 0, stream>>>(source, destination, width, height, alpha, threshold);
    } else if (window == 3) {
        fusion_box_tile<3, Transform><<<grid, block, 0, stream>>>(source, destination, width, height, alpha, threshold);
    } else {
        fusion_box_horizontal<<<grid, block, 0, stream>>>(source, temporary, width, height, window);
        fusion_box_vertical<Transform><<<grid, block, 0, stream>>>(temporary, source,
            destination, width, height, window, alpha, threshold);
    }
}
}

inline cv::Mat Fusion(const std::vector<cv::Mat>& imgs, const FusionOptions& options) {
    using fusion_cuda::check;
    if (imgs.empty() || !options.valid()) return {};
    const int width = imgs[0].cols, height = imgs[0].rows, channels = imgs[0].channels();
    if (imgs[0].empty() || imgs[0].depth() != CV_8U || (channels != 1 && channels != 3)) return {};
    for (const auto& img : imgs)
        if (img.size() != imgs[0].size() || img.type() != imgs[0].type()) return {};
    if (imgs.size() == 1) return imgs[0].clone();
    const size_t pixels = imgs[0].total();
    if (pixels > size_t(std::numeric_limits<int>::max()) || imgs.size() > size_t(std::numeric_limits<int>::max())
        || imgs.size() > std::numeric_limits<size_t>::max() / pixels / sizeof(float)) return {};
    const int total = static_cast<int>(pixels), count = static_cast<int>(imgs.size());
    const size_t imageBytes = pixels * channels, rowBytes = size_t(width) * channels;
    const bool adaptive = count >= 2 * options.focusStep + 1;
    fusion_cuda::Resources r;
    check(cudaStreamCreateWithFlags(&r.stream, cudaStreamNonBlocking));
    check(cudaMalloc(&r.images, imageBytes * count));
    check(cudaMalloc(&r.output, imageBytes));
    check(cudaMalloc(&r.focus, pixels * count * sizeof(float)));
    const bool needsIntermediate = !fusion_cuda::tiled_box_window(options.focusWindow)
        || (adaptive && !fusion_cuda::tiled_box_window(options.consistencyWindow));
    check(cudaMalloc(&r.scratch, pixels * (needsIntermediate ? 3 : 2) * sizeof(float)));
    for (int b = 0; b < 2; ++b) {
        check(cudaMallocHost(&r.pinned[b], imageBytes));
        check(cudaEventCreateWithFlags(&r.copied[b], cudaEventDisableTiming));
    }
    float* gray = r.scratch;
    float* work = gray + pixels;
    float* temp = needsIntermediate ? work + pixels : nullptr;
    const dim3 block(32, 8), grid((width + 31) / 32, (height + 7) / 8);
    const int blocks = (total + 255LL) / 256;
    for (int p = 0; p < count; ++p) {
        const int b = p % 2;
        if (p >= 2) check(cudaEventSynchronize(r.copied[b]));
        if (imgs[p].isContinuous()) std::memcpy(r.pinned[b], imgs[p].data, imageBytes);
        else for (int y = 0; y < height; ++y) std::memcpy(r.pinned[b] + y * rowBytes, imgs[p].ptr(y), rowBytes);
        auto* input = r.images + size_t(p) * imageBytes;
        check(cudaMemcpyAsync(input, r.pinned[b], imageBytes, cudaMemcpyHostToDevice, r.stream));
        check(cudaEventRecord(r.copied[b], r.stream));
        fusion_gray<<<blocks, 256, 0, r.stream>>>(input, gray, total, channels);
        fusion_cuda::compute_box<1>(gray, temp, work, width, height, options.focusWindow, grid, block, r.stream);
        fusion_cuda::compute_box<0>(work, temp, r.focus + size_t(p) * pixels,
            width, height, options.focusWindow, grid, block, r.stream);
        check(cudaGetLastError());
    }
    if (adaptive) {
        fusion_fit_normalize<<<blocks, 256, 0, r.stream>>>(r.focus, work, total, count, options.focusStep);
        fusion_cuda::compute_box<2>(work, temp, gray, width, height, options.consistencyWindow,
            grid, block, r.stream, options.alpha, options.threshold);
        // The consistency pass consumed inverse PSNR, so reuse that plane for phi.
        fusion_median<<<grid, block, 0, r.stream>>>(gray, work, width, height);
    }
    // Each pixel computes weights, denominator and all output channels in one pass.
    fusion_output<<<blocks, 256, 0, r.stream>>>(r.images, r.focus, work, r.output, total, count, channels, adaptive);
    check(cudaGetLastError());
    cv::Mat result(height, width, imgs[0].type());
    check(cudaMemcpyAsync(result.data, r.output, imageBytes, cudaMemcpyDeviceToHost, r.stream));
    check(cudaStreamSynchronize(r.stream));
    return result;
}
