// Fusion.cpp 
//2021.12.9  Xin & Shen qian Update
//具体参数传入图像Mat，输出mat
#include "pch.h"
#include "algorithm.h"

#include <iostream>  
#include <opencv2/core/core.hpp>  
#include <opencv2/opencv.hpp>
#include <opencv2/highgui/highgui.hpp>
#include <opencv2/imgproc/imgproc.hpp>
#include <vector>
#include <algorithm>
#include <cmath>
#include <atomic>
#if defined(_M_X64) && !defined(_M_ARM64EC)
#include <immintrin.h>
#endif

using namespace std;
using namespace cv;

namespace
{
	constexpr float kFocusScale = 1.0f / 255.0f;
	constexpr float kEpsilon = 1e-6f;
	constexpr float kPsnrScale = -8.685889638f;

	inline float clampPositive(float value)
	{
		return std::max(value, kEpsilon);
	}
#if defined(_M_X64) && !defined(_M_ARM64EC)
#pragma float_control(precise, on, push)
template<int C>
__m256 fusionColorValues(__m128i first, __m128i last)
{
	const __m128i left = _mm_shuffle_epi8(first,
		_mm_setr_epi8(C, 3 + C, 6 + C, 9 + C, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
	const __m128i right = _mm_shuffle_epi8(last,
		_mm_setr_epi8(4 + C, 7 + C, 10 + C, 13 + C, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1, -1));
	return _mm256_cvtepi32_ps(_mm256_cvtepu8_epi32(_mm_unpacklo_epi32(left, right)));
}

__m128i roundedFusionPixels(__m256 samples)
{
	const auto values = _mm256_cvtps_epi32(samples);
	const auto words = _mm_packus_epi32(_mm256_castsi256_si128(values), _mm256_extracti128_si256(values, 1));
	return _mm_packus_epi16(words, words);
}

// Eight BGR pixels occupy one 16-byte store and one eight-byte store.
void writeFusionColor(unsigned char* output, __m128i blue, __m128i green, __m128i red)
{
	const auto b0 = _mm_shuffle_epi8(blue, _mm_setr_epi8(0,-1,-1,1,-1,-1,2,-1,-1,3,-1,-1,4,-1,-1,5));
	const auto g0 = _mm_shuffle_epi8(green, _mm_setr_epi8(-1,0,-1,-1,1,-1,-1,2,-1,-1,3,-1,-1,4,-1,-1));
	const auto r0 = _mm_shuffle_epi8(red, _mm_setr_epi8(-1,-1,0,-1,-1,1,-1,-1,2,-1,-1,3,-1,-1,4,-1));
	_mm_storeu_si128(reinterpret_cast<__m128i*>(output), _mm_or_si128(_mm_or_si128(b0, g0), r0));
	const auto b1 = _mm_shuffle_epi8(blue, _mm_setr_epi8(-1,-1,6,-1,-1,7,-1,-1,-1,-1,-1,-1,-1,-1,-1,-1));
	const auto g1 = _mm_shuffle_epi8(green, _mm_setr_epi8(5,-1,-1,6,-1,-1,7,-1,-1,-1,-1,-1,-1,-1,-1,-1));
	const auto r1 = _mm_shuffle_epi8(red, _mm_setr_epi8(-1,5,-1,-1,6,-1,-1,7,-1,-1,-1,-1,-1,-1,-1,-1));
	_mm_storel_epi64(reinterpret_cast<__m128i*>(output + 16), _mm_or_si128(_mm_or_si128(b1, g1), r1));
}

template<int channels, typename Pixel>
__declspec(noinline) int blendFusionRow(const Pixel* const* source, const float* const* focus, int count,
	Pixel* output, int width)
{
	const auto zero = _mm256_setzero_ps();
	const auto epsilon = _mm256_set1_ps(kEpsilon);
	const auto frameCount = _mm256_set1_ps(static_cast<float>(count));
	int x = 0;
	for (; x <= width - 8; x += 8) {
		auto weightSum = zero;
		__m256 weighted[channels], unweighted[channels];
		for (int channel = 0; channel < channels; ++channel) {
			weighted[channel] = zero;
			unweighted[channel] = zero;
		}
		for (int p = 0; p < count; ++p) {
			const auto weights = _mm256_loadu_ps(focus[p] + x);
			weightSum = _mm256_add_ps(weightSum, weights);
			__m256 values[channels];
			if constexpr (channels == 3) {
				const auto* input = reinterpret_cast<const unsigned char*>(source[p] + x);
				const auto first = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input));
				const auto last = _mm_loadu_si128(reinterpret_cast<const __m128i*>(input + 8));
				values[0] = fusionColorValues<0>(first, last);
				values[1] = fusionColorValues<1>(first, last);
				values[2] = fusionColorValues<2>(first, last);
			}
			else {
				const auto bytes = _mm_loadl_epi64(reinterpret_cast<const __m128i*>(source[p] + x));
				values[0] = _mm256_cvtepi32_ps(_mm256_cvtepu8_epi32(bytes));
			}
			for (int channel = 0; channel < channels; ++channel) {
				weighted[channel] = _mm256_add_ps(weighted[channel], _mm256_mul_ps(values[channel], weights));
				unweighted[channel] = _mm256_add_ps(unweighted[channel], values[channel]);
			}
		}
		const auto noEvidence = _mm256_cmp_ps(weightSum, epsilon, _CMP_LE_OQ);
		const auto denominator = _mm256_blendv_ps(weightSum, frameCount, noEvidence);
		if constexpr (channels == 3) {
			// Keep the scalar color path's reciprocal-then-multiply rounding.
			const auto inverse = _mm256_div_ps(_mm256_set1_ps(1.0f), denominator);
			__m128i values[3];
			for (int channel = 0; channel < 3; ++channel) {
				const auto sum = _mm256_blendv_ps(weighted[channel], unweighted[channel], noEvidence);
				values[channel] = roundedFusionPixels(_mm256_mul_ps(sum, inverse));
			}
			writeFusionColor(reinterpret_cast<unsigned char*>(output + x), values[0], values[1], values[2]);
		}
		else {
			const auto sum = _mm256_blendv_ps(weighted[0], unweighted[0], noEvidence);
			const auto values = roundedFusionPixels(_mm256_div_ps(sum, denominator));
			_mm_storel_epi64(reinterpret_cast<__m128i*>(output + x), values);
		}
	}
	_mm256_zeroupper();
	return x;
}
#pragma float_control(pop)

bool defaultFusionControls()
{
	return (_mm_getcsr() & 0xffc0U) == 0x1f80U;
}
#endif

}


void showimages(vector<Mat> sample) {
	Mat temp;
	for (size_t i = 0; i < sample.size(); ++i)
	{
		sample[i].copyTo(temp);
		putText(temp, std::to_string(i+1) + "/" + std::to_string(sample.size()), Point(50, 60), FONT_HERSHEY_SIMPLEX, 1, Scalar(255, 23, 0), 4, 8);//在图片上写文字
		imshow("Result", temp);
		waitKey(50);
	}
	temp.release();
}

Mat gfocus(const Mat& im, int window) {
	CV_Assert(im.type() == CV_32FC1);

	Mat focusMeasure;
	boxFilter(im, focusMeasure, CV_32FC1, Size(window, window), Point(-1, -1), true, BORDER_REPLICATE);
	subtract(im, focusMeasure, focusMeasure);
	multiply(focusMeasure, focusMeasure, focusMeasure);
	boxFilter(focusMeasure, focusMeasure, CV_32FC1, Size(window, window), Point(-1, -1), true, BORDER_REPLICATE);
	return focusMeasure;
}

namespace
{
	void blendFusionRange(const vector<Mat>& imgs, const vector<Mat>& focusMaps, Mat& result,
		const Range& range, const int focusRowOffset, [[maybe_unused]] const bool vectorBlend)
	{
		const int P = static_cast<int>(imgs.size());
		const int N = result.cols;
		const int channels = result.channels();
		if (channels == 3) {
			vector<const float*> focusRows(P);
			vector<const Vec3b*> sourceRows(P);

			for (int row = range.start; row < range.end; ++row)
			{
				for (int p = 0; p < P; ++p)
				{
					focusRows[p] = focusMaps[p].ptr<float>(row - focusRowOffset);
					sourceRows[p] = imgs[p].ptr<Vec3b>(row);
				}

				Vec3b* dstRow = result.ptr<Vec3b>(row);
				int col = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
				if (vectorBlend && defaultFusionControls())
					col = blendFusionRow<3>(sourceRows.data(), focusRows.data(), P, dstRow, N);
#endif
				for (; col < N; ++col)
				{
					float weightSum = 0.0f;
					float blue = 0.0f;
					float green = 0.0f;
					float red = 0.0f;

					for (int p = 0; p < P; ++p)
					{
						const float weight = focusRows[p][col];
						const Vec3b& pixel = sourceRows[p][col];
						weightSum += weight;
						blue += pixel[0] * weight;
						green += pixel[1] * weight;
						red += pixel[2] * weight;
					}

					// A textureless stack has no focus evidence: retain its mean intensity.
					if (weightSum <= kEpsilon) {
						blue = green = red = 0.0f;
						for (int p = 0; p < P; ++p) {
							const Vec3b& pixel = sourceRows[p][col];
							blue += pixel[0]; green += pixel[1]; red += pixel[2];
						}
						weightSum = static_cast<float>(P);
					}
					const float invWeight = 1.0f / weightSum;
					dstRow[col] = Vec3b(
						saturate_cast<uchar>(blue * invWeight),
						saturate_cast<uchar>(green * invWeight),
						saturate_cast<uchar>(red * invWeight));
				}
			}
			return;
		}

		vector<const float*> focusRows(P);
		vector<const uchar*> sourceRows(P);

		for (int row = range.start; row < range.end; ++row)
		{
			for (int p = 0; p < P; ++p)
			{
				focusRows[p] = focusMaps[p].ptr<float>(row - focusRowOffset);
				sourceRows[p] = imgs[p].ptr<uchar>(row);
			}

			uchar* dstRow = result.ptr<uchar>(row);
			int col = 0;
#if defined(_M_X64) && !defined(_M_ARM64EC)
			if (vectorBlend && defaultFusionControls())
				col = blendFusionRow<1>(sourceRows.data(), focusRows.data(), P, dstRow, N);
#endif
			for (; col < N; ++col)
			{
				float weightSum = 0.0f;
				float value = 0.0f;

				for (int p = 0; p < P; ++p)
				{
					const float weight = focusRows[p][col];
					weightSum += weight;
					value += sourceRows[p][col] * weight;
				}

				if (weightSum <= kEpsilon) {
					value = 0.0f;
					for (int p = 0; p < P; ++p) value += sourceRows[p][col];
					weightSum = static_cast<float>(P);
				}
				dstRow[col] = saturate_cast<uchar>(value / weightSum);
			}
		}
	}

	Mat buildFusionFocusMap(const Mat& image, const int focusWindow)
	{
		Mat gray;
		if (image.channels() == 3) {
			cvtColor(image, gray, COLOR_BGR2GRAY);
		}
		else {
			gray = image;
		}
		gray.convertTo(gray, CV_32FC1, kFocusScale);
		return gfocus(gray, focusWindow);
	}
	void applyFusionConfidence(vector<Mat>& focusMaps, const FusionOptions& options)
	{
		const int P = static_cast<int>(focusMaps.size());
		const int M = focusMaps[0].rows;
		const int N = focusMaps[0].cols;
		const int STEP = options.focusStep;
	Mat invPsnr(M, N, CV_32FC1);
	cv::parallel_for_(Range(0, M), [&](const Range& range) {
		vector<float*> focusRows(P);
#if defined(_M_X64) && !defined(_M_ARM64EC)
		const bool reuseSymmetricFit = defaultFusionControls();
#else
		constexpr bool reuseSymmetricFit = false;
#endif
		vector<float> fittedLeft(reuseSymmetricFit ? P : 0);
		for (int row = range.start; row < range.end; ++row) {
			for (int p = 0; p < P; ++p) focusRows[p] = focusMaps[p].ptr<float>(row);
			float* inverseRow = invPsnr.ptr<float>(row);
			for (int col = 0; col < N; ++col) {
				float maximum = focusRows[0][col];
				int peak = 1;
				for (int p = 1; p < P; ++p) {
					if (focusRows[p][col] > maximum) { maximum = focusRows[p][col]; peak = p + 1; }
				}
				maximum = clampPositive(maximum);
				const int center = std::clamp(peak, STEP + 1, P - STEP);
				const int side = peak <= STEP ? center + STEP : center - STEP;
				const float centerValue = clampPositive(focusRows[center - 1][col]);
				// The inherited fit mirrors its endpoints (y3 == y1). In centered
				// coordinates, u=center, A=centerValue, c=(log(side)-log(center))/step^2.
				const float curvature = (std::log(clampPositive(focusRows[side - 1][col])) - std::log(centerValue)) / (STEP * STEP);
				const bool validPeak = curvature < 0.0f;
				float error = 0.0f;
				for (int p = 0; p < P; ++p) {
					float& focus = focusRows[p][col];
					if (validPeak) {
						// Reuse the reflected prediction while accumulating residuals in frame order.
						const int offset = p + 1 - center;
						float fitted;
						if (reuseSymmetricFit && offset == 0) {
							fitted = centerValue;
						}
						else if (reuseSymmetricFit && offset > 0 && offset < center) {
							fitted = fittedLeft[center - 1 - offset];
						}
						else {
							const float delta = static_cast<float>(offset);
							fitted = centerValue * std::exp(curvature * delta * delta);
							if (reuseSymmetricFit && offset < 0) fittedLeft[p] = fitted;
						}
						error += std::abs(focus - fitted);
					}
					focus /= maximum;
				}
				// A non-peak cannot describe a Gaussian focus profile. Assign zero-dB
				// confidence instead of a negative variance and an overflowing exp.
				inverseRow[col] = validPeak ? error / (P * maximum) : 1.0f;
			}
		}
	});
	blur(invPsnr, invPsnr, Size(options.consistencyWindow, options.consistencyWindow), Point(-1, -1), BORDER_REPLICATE);
	max(invPsnr, Scalar(kEpsilon), invPsnr);

	// The confidence image is transformed pointwise before its median filter.
	log(invPsnr, invPsnr);
	invPsnr *= kPsnrScale;

	Mat phi = std::move(invPsnr);
	cv::parallel_for_(Range(0, M), [&](const Range& range) {
		for (int row = range.start; row < range.end; ++row)
		{
			float* phiRow = phi.ptr<float>(row);
			for (int col = 0; col < N; ++col)
			{
				phiRow[col] = 0.5f * (1.0f + std::tanh(options.alpha * (phiRow[col] - options.threshold))) / options.alpha;
			}
		}
	});
	medianBlur(phi, phi, 3);
	cv::parallel_for_(Range(0, M), [&](const Range& range) {
		vector<float*> focusRows(P);

		for (int row = range.start; row < range.end; ++row)
		{
			for (int p = 0; p < P; ++p)
			{
				focusRows[p] = focusMaps[p].ptr<float>(row);
			}

			const float* phiRow = phi.ptr<float>(row);
			for (int col = 0; col < N; ++col)
			{
				const float phiValue = phiRow[col];
				for (int p = 0; p < P; ++p)
				{
					focusRows[p][col] = 0.5f + 0.5f * std::tanh(phiValue * (focusRows[p][col] - 1.0f));
				}
			}
		}
	});
	}

}

Mat fusion(const vector<Mat>& imgs, const FusionOptions& options) {
	if (imgs.empty() || !options.valid()) {
		return Mat();
	}

	const int P = static_cast<int>(imgs.size());
	const int M = imgs[0].rows;
	const int N = imgs[0].cols;
	const int channels = imgs[0].channels();
	const int depth = imgs[0].depth();
	const int STEP = options.focusStep;

	if (P == 1) {
		return imgs[0].clone();
	}

	if (M == 0 || N == 0 || depth != CV_8U || (channels != 1 && channels != 3)) {
		return Mat();
	}

	for (int i = 1; i < P; ++i)
	{
		if (imgs[i].empty() || imgs[i].rows != M || imgs[i].cols != N || imgs[i].channels() != channels || imgs[i].depth() != depth)
		{
			return Mat();
		}
	}

#if defined(_M_X64) && !defined(_M_ARM64EC)
	const bool optimizedControl = defaultFusionControls() && cv::checkHardwareSupport(CV_CPU_AVX2);
	const bool vectorBlend = P <= 4 && imgs[0].total() >= 512 * 1024 && optimizedControl;
	// Wider filters can round the floating-point confidence differently at band seams.
	const bool bandConfidence = optimizedControl && options.focusWindow == 5 && options.consistencyWindow == 3;
#else
	constexpr bool vectorBlend = false;
	constexpr bool bandConfidence = false;
#endif

	const bool needsConfidence = P >= 2 * STEP + 1;
	// Keep each focus band large enough to dominate the neighboring rows needed
	// by the focus and confidence filters.
	constexpr size_t minShallowBandedPixels = 4 * 1024 * 1024;
	constexpr size_t minConfidenceBandedPixels = 12 * 1024 * 1024;
	const size_t minBandedPixels = needsConfidence ? minConfidenceBandedPixels : minShallowBandedPixels;
	constexpr int bandRows = 160;
	constexpr int bandStripes = 4;
	if ((needsConfidence ? bandConfidence : vectorBlend)
		&& M >= 2 * bandStripes * bandRows && imgs[0].total() >= minBandedPixels) {
		Mat result(M, N, imgs[0].type());
		// Each of the two box filters needs half a focus window on either side.
		const int focusHalo = options.focusWindow - 1;
		const int confidenceHalo = needsConfidence ? options.consistencyWindow / 2 + 1 : 0;
		const int bandCount = (M - 1) / bandRows + 1;
		int stripes = bandStripes;
		if (needsConfidence) {
			// Allow more independent confidence bands while bounding retained focus and filter storage.
			constexpr size_t concurrentScratchBytes = 256U * 1024U * 1024U;
			const size_t bandSamples = static_cast<size_t>(N) * (bandRows + 2 * (focusHalo + confidenceHalo));
			const size_t bytesPerBand = bandSamples * sizeof(float) * (static_cast<size_t>(P) + 3);
			const int threadLimit = std::clamp(cv::getNumThreads(), 1, 12);
			stripes = static_cast<int>(std::clamp(concurrentScratchBytes / bytesPerBand, size_t{1}, static_cast<size_t>(threadLimit)));
		}
		std::atomic_bool compatible{true};
		cv::parallel_for_(Range(0, bandCount), [&](const Range& bands) {
#if defined(_M_X64) && !defined(_M_ARM64EC)
			if (needsConfidence && !defaultFusionControls()) {
				compatible.store(false, std::memory_order_relaxed);
				return;
			}
#endif
			vector<Mat> focusMaps(P);
			for (int band = bands.start; band < bands.end; ++band) {
				const int start = band * bandRows;
				const int end = start + std::min(bandRows, M - start);
				const int confidenceStart = std::max(0, start - confidenceHalo);
				const int confidenceEnd = end + std::min(confidenceHalo, M - end);
				const int focusStart = std::max(0, confidenceStart - focusHalo);
				const int focusEnd = confidenceEnd + std::min(focusHalo, M - confidenceEnd);
				for (int p = 0; p < P; ++p) {
					Mat focus = buildFusionFocusMap(imgs[p].rowRange(focusStart, focusEnd), options.focusWindow);
					focusMaps[p] = needsConfidence
						? focus.rowRange(confidenceStart - focusStart, confidenceEnd - focusStart)
						: std::move(focus);
				}
				if (needsConfidence) applyFusionConfidence(focusMaps, options);
				blendFusionRange(imgs, focusMaps, result, Range(start, end),
					needsConfidence ? confidenceStart : focusStart, vectorBlend);
			}
		}, stripes);
		if (compatible.load(std::memory_order_relaxed)) return result;
	}

	vector<Mat> focusMaps(P);
	const auto buildFocusMaps = [&](const Range& range) {
		for (int i = range.start; i < range.end; ++i)
		{
			focusMaps[i] = buildFusionFocusMap(imgs[i], options.focusWindow);
		}
	};

	// Shallow stacks are the normal CPU path. Split independent frames into two
	// stripes, using no more full float planes than the previous serial preparation.
	constexpr size_t parallelFocusPixels = 512 * 1024;
	if (P <= 4 && imgs[0].total() >= parallelFocusPixels)
		cv::parallel_for_(Range(0, P), buildFocusMaps, 2);
	else
		buildFocusMaps(Range(0, P));

	if (needsConfidence) applyFusionConfidence(focusMaps, options);

	Mat result(M, N, imgs[0].type());
	cv::parallel_for_(Range(0, M), [&](const Range& range) {
		blendFusionRange(imgs, focusMaps, result, range, 0, vectorBlend);
	});
	return result;
}






//int main(int argc, char* argv[])
//{
//	std::cout << "景深融合" << endl;
//	clock_t start, end;
//	vector<Mat> imgs;
//
//	size_t P;
//	P = image_name.size();
//	for (size_t i = 0; i < P; i++)
//	{
//		imgs.push_back(imread(image_name[i]));
//	}
//
//	start = clock();
//
//
//	waitKey(1);
//	Mat result = fusion(imgs,2);
//	end = clock();
//	cout << "花费了" << (double)(end - start) / CLOCKS_PER_SEC << "秒" << endl;
//	imshow("Result", result);
//
//	result.release();
//	imgs.clear();
//	waitKey();
//}
