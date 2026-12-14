#include <Windows.h>
#include <wincodec.h>
#include <uxtheme.h>
#include <wil/com.h>
#include <wil/resource.h>
#include <stdio.h>
#include <cmath>
#include <initializer_list>
#include <memory>
#include <optional>
#include <string>
#include "AtlasPreviewGenerator.h"

#pragma comment(lib, "uxtheme.lib")

namespace GlassSettingsNative::AtlasPreview
{
	void LogNative(LPCWSTR message) noexcept
	{
		if (!message)
			return;
		OutputDebugStringW(L"[AtlasPreview.Native] ");
		OutputDebugStringW(message);
		OutputDebugStringW(L"\n");
	}

	void LogNativeHr(LPCWSTR step, HRESULT hr) noexcept
	{
		WCHAR buffer[256]{};
		swprintf_s(buffer, L"%s HRESULT=0x%08X", step, static_cast<unsigned>(hr));
		LogNative(buffer);
	}

	namespace
	{
		int MinInt(int a, int b) noexcept
		{
			return a < b ? a : b;
		}

		int MaxInt(int a, int b) noexcept
		{
			return a > b ? a : b;
		}

		int ClampInt(int value, int minValue, int maxValue) noexcept
		{
			if (value < minValue) return minValue;
			if (value > maxValue) return maxValue;
			return value;
		}

		double MinDouble(double a, double b) noexcept
		{
			return a < b ? a : b;
		}

		double MaxDouble(double a, double b) noexcept
		{
			return a > b ? a : b;
		}

		BYTE ClampByte(int value) noexcept
		{
			if (value <= 0) return 0;
			if (value >= 255) return 255;
			return static_cast<BYTE>(value);
		}

		std::optional<RECT> GetRect(const RectMap& rects, int partId, int stateId) noexcept
		{
			const auto key = MakeLayoutKey(partId, stateId, TMT_ATLASRECT);
			const auto it = rects.find(key);
			if (it == rects.end())
				return std::nullopt;
			return it->second;
		}

		std::optional<ThemeMargins> TryGetMargins(
			const MarginsMap& margins,
			int partId,
			int stateId,
			int propId) noexcept
		{
			const auto key = MakeLayoutKey(partId, stateId, propId);
			const auto it = margins.find(key);
			if (it == margins.end())
				return std::nullopt;
			return it->second;
		}

		ThemeMargins GetMarginsOrZero(
			const MarginsMap& margins,
			int partId,
			int stateId,
			int propId) noexcept
		{
			if (const auto found = TryGetMargins(margins, partId, stateId, propId))
				return *found;
			return ThemeMargins{};
		}

		int RectWidth(const RECT& rect) noexcept
		{
			return rect.right - rect.left;
		}

		int RectHeight(const RECT& rect) noexcept
		{
			return rect.bottom - rect.top;
		}

		// Source-over в premultiplied PBGRA (WIC 32bppPBGRA).
		void BlendPremultipliedPixel(BYTE* dst, const BYTE* src) noexcept
		{
			const UINT srcA = src[3];
			if (srcA == 0)
				return;
			if (srcA == 255)
			{
				dst[0] = src[0];
				dst[1] = src[1];
				dst[2] = src[2];
				dst[3] = src[3];
				return;
			}

			const UINT invA = 255 - srcA;
			const auto mix = [invA](UINT s, UINT d) noexcept -> BYTE
			{
				const UINT v = s + ((d * invA + 127) / 255);
				return v > 255 ? 255 : static_cast<BYTE>(v);
			};

			dst[0] = mix(src[0], dst[0]);
			dst[1] = mix(src[1], dst[1]);
			dst[2] = mix(src[2], dst[2]);
			dst[3] = mix(srcA, dst[3]);
		}

		struct ResolvedPart
		{
			int partId{};
			RECT rect{};
		};

		std::optional<ResolvedPart> ResolveFirstPart(
			const RectMap& rects,
			std::initializer_list<int> partIds) noexcept
		{
			for (const int partId : partIds)
			{
				if (const auto rect = GetRect(rects, partId, STATE_NORMAL))
					return ResolvedPart{ partId, *rect };
			}
			return std::nullopt;
		}

		// Полосы состояний в DWMWindow (uDWM):
		//  • рамки (FRAMETOP / FRAMELEFT / FRAMERIGHT / FRAMEBOTTOM) — 2 состояния (Active, Inactive);
		//  • кнопки (3/5/7/9) и глифы (11..26) — 4 состояния (Normal, Hot, Pushed, Disabled).
		// В uDWM каждое состояние вырезается с InflateRect(&rc, -1, -1): внешний 1px контур
		// служит UV-clamp padding'ом в атласе (CreateBitmapsFromAtlasImageStrip / GetNCAreaHorizontalStripHelper).
		constexpr int kFrameStateCount = 2;
		constexpr int kButtonStateCount = 4;
		constexpr BYTE kVisibleAlphaThreshold = 8;

		RECT GetAtlasStateRect(const RECT& strip, int stateCount, int stateIndex) noexcept
		{
			const int totalW = RectWidth(strip);
			const int totalH = RectHeight(strip);
			if (totalW <= 0 || totalH <= 0)
				return RECT{};

			if (stateCount < 1 || totalH < stateCount)
			{
				stateCount = 1;
				stateIndex = 0;
			}
			stateIndex = ClampInt(stateIndex, 0, stateCount - 1);

			const int stateH = totalH / stateCount;
			if (stateH <= 0)
				return RECT{};

			RECT rc{
				strip.left,
				strip.top + stateIndex * stateH,
				strip.right,
				strip.top + (stateIndex + 1) * stateH
			};

			// Стандартный 1px trim из uDWM (сохраняет 1:1 совпадение с TMT_SIZINGMARGINS / TMT_CONTENTMARGINS).
			if (RectWidth(rc) > 2 && RectHeight(rc) > 2)
			{
				rc.left += 1;
				rc.top += 1;
				rc.right -= 1;
				rc.bottom -= 1;
			}
			return rc;
		}

		bool HasVisibleAlpha(
			const BYTE* atlas,
			UINT stride,
			UINT atlasW,
			UINT atlasH,
			const RECT& r) noexcept
		{
			const int l = MaxInt(0, r.left);
			const int t = MaxInt(0, r.top);
			const int rr = MinInt(static_cast<int>(atlasW), r.right);
			const int bb = MinInt(static_cast<int>(atlasH), r.bottom);
			if (rr <= l || bb <= t)
				return false;

			for (int y = t; y < bb; ++y)
			{
				const BYTE* row = atlas + static_cast<size_t>(y) * stride;
				for (int x = l; x < rr; ++x)
				{
					if (row[static_cast<size_t>(x) * 4 + 3] >= kVisibleAlphaThreshold)
						return true;
				}
			}
			return false;
		}

		// Blit из [srcRect] в [dstX, dstY, dstWidth, dstHeight] с обрезкой по границам preview:
		//  • 1:1 — точное попиксельное копирование без размытия 1px граней;
		//  • сжатие > 2x по любой оси — area-averaging (гладкие стеклянные блики Vista/Win7);
		//  • иначе — билинейная фильтрация в premultiplied PBGRA с clamp внутри srcRect.
		HRESULT BlitStretch(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			RECT srcRect,
			int dstX,
			int dstY,
			int dstWidth,
			int dstHeight) noexcept
		{
			if (dstWidth <= 0 || dstHeight <= 0 || atlasWidth == 0 || atlasHeight == 0)
				return S_OK;

			const int sx = ClampInt(srcRect.left, 0, static_cast<int>(atlasWidth) - 1);
			const int sy = ClampInt(srcRect.top, 0, static_cast<int>(atlasHeight) - 1);
			const int srw = MinInt(srcRect.right, static_cast<int>(atlasWidth)) - sx;
			const int srh = MinInt(srcRect.bottom, static_cast<int>(atlasHeight)) - sy;
			if (srw <= 0 || srh <= 0)
				return S_OK;

			UINT previewWidth{}, previewHeight{};
			RETURN_IF_FAILED(preview->GetSize(&previewWidth, &previewHeight));

			const int clipX0 = MaxInt(0, dstX);
			const int clipY0 = MaxInt(0, dstY);
			const int clipX1 = MinInt(static_cast<int>(previewWidth), dstX + dstWidth);
			const int clipY1 = MinInt(static_cast<int>(previewHeight), dstY + dstHeight);
			if (clipX0 >= clipX1 || clipY0 >= clipY1)
				return S_OK;

			const int lockW = clipX1 - clipX0;
			const int lockH = clipY1 - clipY0;
			const int oxBase = clipX0 - dstX;
			const int oyBase = clipY0 - dstY;

			WICRect lockRect{ clipX0, clipY0, lockW, lockH };
			wil::com_ptr<IWICBitmapLock> lock;
			RETURN_IF_FAILED(preview->Lock(&lockRect, WICBitmapLockWrite, lock.put()));

			UINT dstStride{};
			UINT dstBufferSize{};
			BYTE* dstBuffer{};
			RETURN_IF_FAILED(lock->GetStride(&dstStride));
			RETURN_IF_FAILED(lock->GetDataPointer(&dstBufferSize, &dstBuffer));

			const auto atlasBufferSize = static_cast<size_t>(atlasStride) * atlasHeight;

			if (srw == dstWidth && srh == dstHeight)
			{
				for (int ly = 0; ly < lockH; ++ly)
				{
					const int srcY = sy + oyBase + ly;
					const size_t srcRow = static_cast<size_t>(srcY) * atlasStride;
					BYTE* dstRow = dstBuffer + static_cast<size_t>(ly) * dstStride;
					for (int lx = 0; lx < lockW; ++lx)
					{
						const int srcX = sx + oxBase + lx;
						const size_t srcOffset = srcRow + static_cast<size_t>(srcX) * 4;
						if (srcOffset + 3 < atlasBufferSize)
						{
							BlendPremultipliedPixel(dstRow + static_cast<size_t>(lx) * 4, atlasBuffer + srcOffset);
						}
					}
				}
				return S_OK;
			}

			const bool downscale = (srw > dstWidth * 2) || (srh > dstHeight * 2);
			if (downscale)
			{
				for (int ly = 0; ly < lockH; ++ly)
				{
					const int oy = oyBase + ly;
					const double sy0f = static_cast<double>(oy) * srh / dstHeight;
					const double sy1f = static_cast<double>(oy + 1) * srh / dstHeight;
					const int iy0 = ClampInt(static_cast<int>(std::floor(sy0f)), 0, srh - 1);
					int iy1 = ClampInt(static_cast<int>(std::floor(sy1f - 1e-6)), 0, srh - 1);
					if (iy1 < iy0)
						iy1 = iy0;

					BYTE* dstRow = dstBuffer + static_cast<size_t>(ly) * dstStride;
					for (int lx = 0; lx < lockW; ++lx)
					{
						const int ox = oxBase + lx;
						const double sx0f = static_cast<double>(ox) * srw / dstWidth;
						const double sx1f = static_cast<double>(ox + 1) * srw / dstWidth;
						const int ix0 = ClampInt(static_cast<int>(std::floor(sx0f)), 0, srw - 1);
						int ix1 = ClampInt(static_cast<int>(std::floor(sx1f - 1e-6)), 0, srw - 1);
						if (ix1 < ix0)
							ix1 = ix0;

						double c0 = 0.0, c1 = 0.0, c2 = 0.0, c3 = 0.0, wSum = 0.0;
						for (int py = iy0; py <= iy1; ++py)
						{
							double wy = MinDouble(sy1f, static_cast<double>(py + 1)) - MaxDouble(sy0f, static_cast<double>(py));
							if (wy <= 0.0)
								wy = 1.0;
							const size_t srcRow = static_cast<size_t>(sy + py) * atlasStride;
							for (int px = ix0; px <= ix1; ++px)
							{
								double wx = MinDouble(sx1f, static_cast<double>(px + 1)) - MaxDouble(sx0f, static_cast<double>(px));
								if (wx <= 0.0)
									wx = 1.0;
								const double w = wx * wy;
								const size_t si = srcRow + static_cast<size_t>(sx + px) * 4;
								if (si + 3 < atlasBufferSize)
								{
									c0 += atlasBuffer[si] * w;
									c1 += atlasBuffer[si + 1] * w;
									c2 += atlasBuffer[si + 2] * w;
									c3 += atlasBuffer[si + 3] * w;
									wSum += w;
								}
							}
						}

						if (wSum > 0.0)
						{
							const BYTE sample[4] = {
								ClampByte(static_cast<int>(c0 / wSum + 0.5)),
								ClampByte(static_cast<int>(c1 / wSum + 0.5)),
								ClampByte(static_cast<int>(c2 / wSum + 0.5)),
								ClampByte(static_cast<int>(c3 / wSum + 0.5)),
							};
							BlendPremultipliedPixel(dstRow + static_cast<size_t>(lx) * 4, sample);
						}
					}
				}
				return S_OK;
			}

			for (int ly = 0; ly < lockH; ++ly)
			{
				const int oy = oyBase + ly;
				int y0{}, y1{};
				double fy{};
				if (srh == 1)
				{
					y0 = y1 = sy;
					fy = 0.0;
				}
				else
				{
					double fySrc = (static_cast<double>(oy) + 0.5) * srh / dstHeight - 0.5;
					fySrc = MaxDouble(0.0, MinDouble(static_cast<double>(srh - 1), fySrc));
					const int iy = static_cast<int>(std::floor(fySrc));
					y0 = sy + iy;
					y1 = sy + MinInt(srh - 1, iy + 1);
					fy = fySrc - iy;
				}

				const size_t row0 = static_cast<size_t>(y0) * atlasStride;
				const size_t row1 = static_cast<size_t>(y1) * atlasStride;
				BYTE* dstRow = dstBuffer + static_cast<size_t>(ly) * dstStride;

				for (int lx = 0; lx < lockW; ++lx)
				{
					const int ox = oxBase + lx;
					int x0{}, x1{};
					double fx{};
					if (srw == 1)
					{
						x0 = x1 = sx;
						fx = 0.0;
					}
					else
					{
						double fxSrc = (static_cast<double>(ox) + 0.5) * srw / dstWidth - 0.5;
						fxSrc = MaxDouble(0.0, MinDouble(static_cast<double>(srw - 1), fxSrc));
						const int ix = static_cast<int>(std::floor(fxSrc));
						x0 = sx + ix;
						x1 = sx + MinInt(srw - 1, ix + 1);
						fx = fxSrc - ix;
					}

					const size_t i00 = row0 + static_cast<size_t>(x0) * 4;
					const size_t i10 = row0 + static_cast<size_t>(x1) * 4;
					const size_t i01 = row1 + static_cast<size_t>(x0) * 4;
					const size_t i11 = row1 + static_cast<size_t>(x1) * 4;
					if (i00 + 3 >= atlasBufferSize || i10 + 3 >= atlasBufferSize ||
						i01 + 3 >= atlasBufferSize || i11 + 3 >= atlasBufferSize)
					{
						continue;
					}

					const double w00 = (1.0 - fx) * (1.0 - fy);
					const double w10 = fx * (1.0 - fy);
					const double w01 = (1.0 - fx) * fy;
					const double w11 = fx * fy;

					const BYTE sample[4] = {
						ClampByte(static_cast<int>(atlasBuffer[i00] * w00 + atlasBuffer[i10] * w10 + atlasBuffer[i01] * w01 + atlasBuffer[i11] * w11 + 0.5)),
						ClampByte(static_cast<int>(atlasBuffer[i00 + 1] * w00 + atlasBuffer[i10 + 1] * w10 + atlasBuffer[i01 + 1] * w01 + atlasBuffer[i11 + 1] * w11 + 0.5)),
						ClampByte(static_cast<int>(atlasBuffer[i00 + 2] * w00 + atlasBuffer[i10 + 2] * w10 + atlasBuffer[i01 + 2] * w01 + atlasBuffer[i11 + 2] * w11 + 0.5)),
						ClampByte(static_cast<int>(atlasBuffer[i00 + 3] * w00 + atlasBuffer[i10 + 3] * w10 + atlasBuffer[i01 + 3] * w01 + atlasBuffer[i11 + 3] * w11 + 0.5)),
					};
					BlendPremultipliedPixel(dstRow + static_cast<size_t>(lx) * 4, sample);
				}
			}

			return S_OK;
		}

		// Source-over в premultiplied PBGRA; alphaPercent — 100 = без изменений.
		void BlendPremultipliedPixelScaled(BYTE* dst, const BYTE* src, UINT alphaPercent) noexcept
		{
			if (alphaPercent == 0)
				return;

			UINT srcA = src[3];
			if (alphaPercent != 100)
			{
				srcA = static_cast<UINT>((srcA * alphaPercent + 50) / 100);
				if (srcA > 255)
					srcA = 255;
			}

			if (srcA == 0)
				return;

			BYTE scaled[4];
			if (srcA == src[3])
			{
				scaled[0] = src[0];
				scaled[1] = src[1];
				scaled[2] = src[2];
				scaled[3] = static_cast<BYTE>(srcA);
			}
			else
			{
				const UINT origA = src[3];
				if (origA == 0)
					return;
				scaled[0] = static_cast<BYTE>((src[0] * srcA + origA - 1) / origA);
				scaled[1] = static_cast<BYTE>((src[1] * srcA + origA - 1) / origA);
				scaled[2] = static_cast<BYTE>((src[2] * srcA + origA - 1) / origA);
				scaled[3] = static_cast<BYTE>(srcA);
			}

			BlendPremultipliedPixel(dst, scaled);
		}

		HRESULT BlitStretchAlphaScaled(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			RECT srcRect,
			int dstX,
			int dstY,
			int dstWidth,
			int dstHeight,
			UINT alphaPercent) noexcept
		{
			if (alphaPercent == 0)
				return S_OK;

			if (dstWidth <= 0 || dstHeight <= 0)
				return S_OK;

			const int srcWidth = RectWidth(srcRect);
			const int srcHeight = RectHeight(srcRect);
			if (srcWidth <= 0 || srcHeight <= 0)
				return S_OK;

			if (dstX < 0 || dstY < 0)
				return S_OK;

			UINT previewWidth{}, previewHeight{};
			RETURN_IF_FAILED(preview->GetSize(&previewWidth, &previewHeight));
			if (dstX + dstWidth > static_cast<int>(previewWidth) ||
				dstY + dstHeight > static_cast<int>(previewHeight))
			{
				return S_OK;
			}

			WICRect lockRect{ dstX, dstY, dstWidth, dstHeight };
			wil::com_ptr<IWICBitmapLock> lock;
			RETURN_IF_FAILED(preview->Lock(&lockRect, WICBitmapLockWrite, lock.put()));

			UINT dstStride{};
			UINT dstBufferSize{};
			BYTE* dstBuffer{};
			RETURN_IF_FAILED(lock->GetStride(&dstStride));
			RETURN_IF_FAILED(lock->GetDataPointer(&dstBufferSize, &dstBuffer));

			const auto atlasBufferSize = static_cast<size_t>(atlasStride) * atlasHeight;

			for (int y = 0; y < dstHeight; ++y)
			{
				const int srcY = srcRect.top + (y * srcHeight / dstHeight);
				if (srcY < 0 || srcY >= static_cast<int>(atlasHeight))
					continue;

				for (int x = 0; x < dstWidth; ++x)
				{
					const int srcX = srcRect.left + (x * srcWidth / dstWidth);
					if (srcX < 0 || srcX >= static_cast<int>(atlasWidth))
						continue;

					const auto srcOffset = static_cast<size_t>(srcY) * atlasStride + static_cast<size_t>(srcX) * 4;
					const auto dstOffset = static_cast<size_t>(y) * dstStride + static_cast<size_t>(x) * 4;

					if (srcOffset + 3 < atlasBufferSize && dstOffset + 3 < dstBufferSize)
					{
						BlendPremultipliedPixelScaled(
							dstBuffer + dstOffset,
							atlasBuffer + srcOffset,
							alphaPercent);
					}
				}
			}

			return S_OK;
		}

		// Координаты 9-slice вдоль одной оси (точный алгоритм uDWM CDrawNineGridInstruction::GetNineGridLayout):
		// если сумма противоположных полей не помещается в длину, обе внутренние границы
		// схлопываются в одну пропорциональную точку.
		void ComputeNineGridCoords(int marginStart, int marginEnd, int length, int outCoords[4]) noexcept
		{
			const int ms = MaxInt(0, marginStart);
			const int me = MaxInt(0, marginEnd);
			outCoords[0] = 0;
			if (ms + me > length)
			{
				const int split = (ms + me > 0) ? (length * ms / (ms + me)) : 0;
				outCoords[1] = split;
				outCoords[2] = split;
			}
			else
			{
				outCoords[1] = ms;
				outCoords[2] = length - me;
			}
			outCoords[3] = length;
		}

		// Точный 9-slice рендер uDWM (CMeshImage::AppendMeshNineGrid):
		//  • углы/грани из TMT_SIZINGMARGINS не искажаются;
		//  • при схлопнутой центральной ячейке источника (например Rounded Corners TOPFRAME
		//    с cyTop == srcH) выполняется clamp-to-edge по граничной строке/столбцу, как на GPU.
		HRESULT BlitNineGrid(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			RECT srcRect,
			ThemeMargins margins,
			int dstX,
			int dstY,
			int dstWidth,
			int dstHeight) noexcept
		{
			const int srcWidth = RectWidth(srcRect);
			const int srcHeight = RectHeight(srcRect);
			if (srcWidth <= 0 || srcHeight <= 0 || dstWidth <= 0 || dstHeight <= 0)
				return S_OK;

			int srcXs[4]{}, srcYs[4]{}, dstXs[4]{}, dstYs[4]{};
			ComputeNineGridCoords(margins.cxLeftWidth, margins.cxRightWidth, srcWidth, srcXs);
			ComputeNineGridCoords(margins.cyTopHeight, margins.cyBottomHeight, srcHeight, srcYs);
			ComputeNineGridCoords(margins.cxLeftWidth, margins.cxRightWidth, dstWidth, dstXs);
			ComputeNineGridCoords(margins.cyTopHeight, margins.cyBottomHeight, dstHeight, dstYs);

			for (int row = 0; row < 3; ++row)
			{
				const int cellDstY = dstY + dstYs[row];
				const int cellDstH = dstYs[row + 1] - dstYs[row];
				if (cellDstH <= 0)
					continue;

				int cellSrcY = srcRect.top + srcYs[row];
				int cellSrcH = srcYs[row + 1] - srcYs[row];
				if (cellSrcH <= 0)
				{
					if (row == 1)
					{
						cellSrcY = srcRect.top + ClampInt(srcYs[1] - 1, 0, srcHeight - 1);
						cellSrcH = 1;
					}
					else
					{
						continue;
					}
				}

				for (int col = 0; col < 3; ++col)
				{
					const int cellDstX = dstX + dstXs[col];
					const int cellDstW = dstXs[col + 1] - dstXs[col];
					if (cellDstW <= 0)
						continue;

					int cellSrcX = srcRect.left + srcXs[col];
					int cellSrcW = srcXs[col + 1] - srcXs[col];
					if (cellSrcW <= 0)
					{
						if (col == 1)
						{
							cellSrcX = srcRect.left + ClampInt(srcXs[1] - 1, 0, srcWidth - 1);
							cellSrcW = 1;
						}
						else
						{
							continue;
						}
					}

					const RECT cellSrc{ cellSrcX, cellSrcY, cellSrcX + cellSrcW, cellSrcY + cellSrcH };
					RETURN_IF_FAILED(BlitStretch(
						preview,
						atlasBuffer,
						atlasWidth,
						atlasHeight,
						atlasStride,
						cellSrc,
						cellDstX,
						cellDstY,
						cellDstW,
						cellDstH));
				}
			}

			return S_OK;
		}

		// Оценка не-премультиплицированной яркости (0..255) пикселя 32bppPBGRA.
		int PremulPixelLuma(const BYTE* p) noexcept
		{
			const int a = p[3];
			if (a == 0)
				return 0;
			const int r = MinInt(255, (static_cast<int>(p[2]) * 255 + a / 2) / a);
			const int g = MinInt(255, (static_cast<int>(p[1]) * 255 + a / 2) / a);
			const int b = MinInt(255, (static_cast<int>(p[0]) * 255 + a / 2) / a);
			return (r * 30 + g * 59 + b * 11) / 100;
		}

		struct CornerCutMask
		{
			static constexpr int kMaxRows = 12;
			int rowCount{};
			int cuts[kMaxRows]{};
		};

		// В скруглённых Aero-атласах (Windows Vista Aero, Windows 7 Aero, Rounded Corners)
		// пиксели TOPFRAME / FRAMEBOTTOM снаружи скруглённого угла содержат запечённую
		// полупрозрачную тёмную тень окна (R=G=B=0, A=37..146), а в Windows 7 Basic —
		// прозрачный уголок (A=0). На живом окне DWM подложка стекла и отражение обрезаны
		// по скруглённой дуге, поэтому за дугой лежит чистая тень (переходящая в SHADOW_*).
		//
		// Детектор активируется ТОЛЬКО когда угловой пиксель существенно прозрачнее
		// прямой внешней грани (cornerA < 80% edgeA) — квадратные темы (cornerA == edgeA)
		// гарантированно не затрагиваются.
		CornerCutMask DetectRoundedCornerShadowCuts(
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			const RECT& stripRect,
			bool isRight,
			bool isBottom) noexcept
		{
			CornerCutMask mask{};
			const int tw = RectWidth(stripRect);
			const int th = RectHeight(stripRect);
			if (tw < 6 || th < 4 || atlasWidth == 0 || atlasHeight == 0)
				return mask;

			const auto atlasSize = static_cast<size_t>(atlasStride) * atlasHeight;
			const auto samplePixel = [&](int x, int y) noexcept -> const BYTE*
			{
				if (x < 0 || y < 0 || x >= static_cast<int>(atlasWidth) || y >= static_cast<int>(atlasHeight))
					return nullptr;
				const size_t off = static_cast<size_t>(y) * atlasStride + static_cast<size_t>(x) * 4;
				return (off + 3 < atlasSize) ? (atlasBuffer + off) : nullptr;
			};

			const int edgeY = isBottom ? (stripRect.bottom - 1) : stripRect.top;
			const int sideY = isBottom
				? (stripRect.bottom - 1 - MinInt(th - 1, MaxInt(3, th / 2)))
				: (stripRect.top + MinInt(th - 1, MaxInt(4, th / 2)));
			const int edgeX = isRight ? (stripRect.right - 1) : stripRect.left;
			const BYTE* midEdge = samplePixel(stripRect.left + tw / 2, edgeY);
			const BYTE* sideMid = samplePixel(edgeX, sideY);
			const BYTE* cornerPx = samplePixel(edgeX, edgeY);
			if (!midEdge || !sideMid || !cornerPx)
				return mask;

			const int edgeA = MinInt(midEdge[3], sideMid[3]);
			if (edgeA < 32)
				return mask;

			const int cornerA = cornerPx[3];
			if (cornerA >= (edgeA * 80) / 100)
				return mask;

			const int borderAlphaThreshold = (edgeA * 96) / 100;
			const int maxScanX = MinInt(CornerCutMask::kMaxRows, tw / 2);
			const int maxScanY = MinInt(CornerCutMask::kMaxRows, th);

			int prevCut = maxScanX;
			for (int dy = 0; dy < maxScanY; ++dy)
			{
				const int y = isBottom ? (stripRect.bottom - 1 - dy) : (stripRect.top + dy);
				int cut = 0;
				for (int dx = 0; dx < prevCut; ++dx)
				{
					const int x = isRight ? (stripRect.right - 1 - dx) : (stripRect.left + dx);
					const BYTE* p = samplePixel(x, y);
					if (!p)
						break;

					if (p[3] >= borderAlphaThreshold || PremulPixelLuma(p) >= 36)
						break;

					// Если внутренний сосед (по X или Y) уже яркий — текущий пиксель является
					// 1px тёмной окантовкой самой скруглённой дуги: сохраняем его.
					const int xIn = isRight ? (stripRect.right - 1 - (dx + 1)) : (stripRect.left + dx + 1);
					const int yIn = isBottom ? (stripRect.bottom - 1 - (dy + 1)) : (stripRect.top + dy + 1);
					const BYTE* pInX = (dx + 1 < tw) ? samplePixel(xIn, y) : nullptr;
					const BYTE* pInY = (dy + 1 < th) ? samplePixel(x, yIn) : nullptr;
					if ((pInX && PremulPixelLuma(pInX) >= 60) || (pInY && PremulPixelLuma(pInY) >= 60))
						break;

					++cut;
				}
				if (cut == 0)
					break;

				mask.cuts[mask.rowCount++] = cut;
				prevCut = cut;
			}

			return mask;
		}

		HRESULT ClearRoundedCornerMask(
			IWICBitmap* preview,
			const CornerCutMask& mask,
			int winL,
			int winT,
			int winR,
			int winB,
			int srcCapWidth,
			int dstBorderWidth,
			bool isRight,
			bool isBottom) noexcept
		{
			const int winW = winR - winL;
			const int winH = winB - winT;
			if (mask.rowCount <= 0 || dstBorderWidth <= 0 || winW <= 0 || winH <= 0)
				return S_OK;

			UINT previewW{}, previewH{};
			RETURN_IF_FAILED(preview->GetSize(&previewW, &previewH));
			const int outW = static_cast<int>(previewW);
			const int outH = static_cast<int>(previewH);
			const int rows = MinInt(mask.rowCount, winH);
			if (rows <= 0 || outW <= 0 || outH <= 0)
				return S_OK;

			WICRect lockRect{ 0, 0, outW, outH };
			wil::com_ptr<IWICBitmapLock> lock;
			RETURN_IF_FAILED(preview->Lock(&lockRect, WICBitmapLockWrite, lock.put()));

			UINT dstStride{};
			UINT dstBufferSize{};
			BYTE* dstBuffer{};
			RETURN_IF_FAILED(lock->GetStride(&dstStride));
			RETURN_IF_FAILED(lock->GetDataPointer(&dstBufferSize, &dstBuffer));

			const int maxCutX = MinInt(dstBorderWidth, winW / 2);
			for (int dy = 0; dy < rows; ++dy)
			{
				const int y = isBottom ? (winB - 1 - dy) : (winT + dy);
				if (y < 0 || y >= outH)
					continue;

				int cut = mask.cuts[dy];
				if (srcCapWidth > 0 && dstBorderWidth < srcCapWidth)
					cut = (cut * dstBorderWidth + srcCapWidth / 2) / srcCapWidth;
				cut = ClampInt(cut, 0, maxCutX);

				BYTE* row = dstBuffer + static_cast<size_t>(y) * dstStride;
				for (int dx = 0; dx < cut; ++dx)
				{
					const int x = isRight ? (winR - 1 - dx) : (winL + dx);
					if (x < 0 || x >= outW)
						continue;
					const size_t off = static_cast<size_t>(x) * 4;
					if (static_cast<size_t>(y) * dstStride + off + 3 < dstBufferSize)
					{
						row[off] = 0;
						row[off + 1] = 0;
						row[off + 2] = 0;
						row[off + 3] = 0;
					}
				}
			}

			return S_OK;
		}

		// Для скруглённых атласов, у которых угловой пиксель рамки прозрачен (A=0, без запечённой
		// угловой тени — например Windows 7 Basic), но вокруг окна есть части SHADOW_*,
		// заполняет оставшийся A=0 уголок плавным продолжением соседних пикселей тени.
		HRESULT FillTransparentCornerShadowNotches(
			IWICBitmap* preview,
			const CornerCutMask& mask,
			int winL,
			int winT,
			int winR,
			int winB,
			int srcCapWidth,
			int dstBorderWidth,
			bool isRight,
			bool isBottom) noexcept
		{
			const int winW = winR - winL;
			const int winH = winB - winT;
			if (mask.rowCount <= 0 || dstBorderWidth <= 0 || winW <= 0 || winH <= 0)
				return S_OK;

			UINT previewW{}, previewH{};
			RETURN_IF_FAILED(preview->GetSize(&previewW, &previewH));
			const int outW = static_cast<int>(previewW);
			const int outH = static_cast<int>(previewH);
			const int rows = MinInt(mask.rowCount, winH);
			if (rows <= 0 || outW <= 0 || outH <= 0)
				return S_OK;

			WICRect lockRect{ 0, 0, outW, outH };
			wil::com_ptr<IWICBitmapLock> lock;
			RETURN_IF_FAILED(preview->Lock(&lockRect, WICBitmapLockWrite, lock.put()));

			UINT dstStride{};
			UINT dstBufferSize{};
			BYTE* dstBuffer{};
			RETURN_IF_FAILED(lock->GetStride(&dstStride));
			RETURN_IF_FAILED(lock->GetDataPointer(&dstBufferSize, &dstBuffer));

			const auto getPx = [&](int x, int y) noexcept -> BYTE*
			{
				if (x < 0 || y < 0 || x >= outW || y >= outH)
					return nullptr;
				const size_t off = static_cast<size_t>(y) * dstStride + static_cast<size_t>(x) * 4;
				return (off + 3 < dstBufferSize) ? (dstBuffer + off) : nullptr;
			};

			const int outSideX = isRight ? winR : (winL - 1);
			const int outVertY = isBottom ? winB : (winT - 1);
			const int maxCutX = MinInt(dstBorderWidth, winW / 2);

			for (int dy = 0; dy < rows; ++dy)
			{
				const int y = isBottom ? (winB - 1 - dy) : (winT + dy);
				int cut = mask.cuts[dy];
				if (srcCapWidth > 0 && dstBorderWidth < srcCapWidth)
					cut = (cut * dstBorderWidth + srcCapWidth / 2) / srcCapWidth;
				cut = ClampInt(cut, 0, maxCutX);

				for (int dx = 0; dx < cut; ++dx)
				{
					const int x = isRight ? (winR - 1 - dx) : (winL + dx);
					BYTE* px = getPx(x, y);
					if (!px || px[3] != 0)
						continue;

					const BYTE* pSide = getPx(outSideX, y);
					const BYTE* pVert = getPx(x, outVertY);
					const bool hasSide = pSide && pSide[3] > 0;
					const bool hasVert = pVert && pVert[3] > 0;
					if (hasSide && hasVert)
					{
						px[0] = static_cast<BYTE>((static_cast<int>(pSide[0]) + pVert[0] + 1) / 2);
						px[1] = static_cast<BYTE>((static_cast<int>(pSide[1]) + pVert[1] + 1) / 2);
						px[2] = static_cast<BYTE>((static_cast<int>(pSide[2]) + pVert[2] + 1) / 2);
						px[3] = static_cast<BYTE>((static_cast<int>(pSide[3]) + pVert[3] + 1) / 2);
					}
					else if (hasSide)
					{
						px[0] = pSide[0]; px[1] = pSide[1]; px[2] = pSide[2]; px[3] = pSide[3];
					}
					else if (hasVert)
					{
						px[0] = pVert[0]; px[1] = pVert[1]; px[2] = pVert[2]; px[3] = pVert[3];
					}
				}
			}

			return S_OK;
		}

		// Заливка «стекла» строго внутри области окна [winL..winR, winT..winB].
		// Цвет соответствует PreviewGlassFillBrush (#59AECCE6) в Resources/PreviewBrushes.xaml.
		HRESULT FillGlassSubstrate(
			IWICBitmap* preview,
			int winL,
			int winT,
			int winR,
			int winB) noexcept
		{
			UINT previewW{}, previewH{};
			RETURN_IF_FAILED(preview->GetSize(&previewW, &previewH));

			const int x0 = MaxInt(0, winL);
			const int y0 = MaxInt(0, winT);
			const int x1 = MinInt(static_cast<int>(previewW), winR);
			const int y1 = MinInt(static_cast<int>(previewH), winB);
			if (x0 >= x1 || y0 >= y1)
				return S_OK;

			WICRect lockRect{ x0, y0, x1 - x0, y1 - y0 };
			wil::com_ptr<IWICBitmapLock> lock;
			RETURN_IF_FAILED(preview->Lock(&lockRect, WICBitmapLockWrite, lock.put()));

			UINT dstStride{};
			UINT dstBufferSize{};
			BYTE* dstBuffer{};
			RETURN_IF_FAILED(lock->GetStride(&dstStride));
			RETURN_IF_FAILED(lock->GetDataPointer(&dstBufferSize, &dstBuffer));

			// #59AECCE6 в premultiplied 32bppPBGRA (B, G, R, A).
			constexpr BYTE kA = 0x59;
			constexpr BYTE kR = static_cast<BYTE>((0xAE * kA + 127) / 255);
			constexpr BYTE kG = static_cast<BYTE>((0xCC * kA + 127) / 255);
			constexpr BYTE kB = static_cast<BYTE>((0xE6 * kA + 127) / 255);

			const int w = x1 - x0;
			const int h = y1 - y0;
			for (int y = 0; y < h; ++y)
			{
				BYTE* row = dstBuffer + static_cast<size_t>(y) * dstStride;
				for (int x = 0; x < w; ++x)
				{
					const size_t off = static_cast<size_t>(x) * 4;
					if (static_cast<size_t>(y) * dstStride + off + 3 < dstBufferSize)
					{
						row[off] = kB;
						row[off + 1] = kG;
						row[off + 2] = kR;
						row[off + 3] = kA;
					}
				}
			}

			return S_OK;
		}

		enum class ShadowSide
		{
			Left,
			Right,
			Top,
			Bottom
		};

		// Измеряет видимую толщину тени (от грани окна наружу, alpha >= threshold),
		// чтобы невидимые пустые поля по краям PNG (например в Windows 10) не съедали холст.
		int MeasureShadowVisibleExtent(
			const BYTE* atlas,
			UINT atlasW,
			UINT atlasH,
			UINT atlasStride,
			const RECT& r,
			ShadowSide side,
			BYTE threshold = 2) noexcept
		{
			const int l = MaxInt(0, r.left);
			const int t = MaxInt(0, r.top);
			const int rr = MinInt(static_cast<int>(atlasW), r.right);
			const int bb = MinInt(static_cast<int>(atlasH), r.bottom);
			if (rr <= l || bb <= t)
				return 0;

			const auto atlasSize = static_cast<size_t>(atlasStride) * atlasH;
			const auto alphaAt = [&](int x, int y) noexcept -> BYTE
			{
				const size_t off = static_cast<size_t>(y) * atlasStride + static_cast<size_t>(x) * 4 + 3;
				return off < atlasSize ? atlas[off] : 0;
			};

			switch (side)
			{
			case ShadowSide::Left:
				for (int x = l; x < rr; ++x)
				{
					for (int y = t; y < bb; ++y)
					{
						if (alphaAt(x, y) >= threshold)
							return rr - x;
					}
				}
				return 0;

			case ShadowSide::Right:
				for (int x = rr - 1; x >= l; --x)
				{
					for (int y = t; y < bb; ++y)
					{
						if (alphaAt(x, y) >= threshold)
							return (x - l) + 1;
					}
				}
				return 0;

			case ShadowSide::Top:
				for (int y = t; y < bb; ++y)
				{
					for (int x = l; x < rr; ++x)
					{
						if (alphaAt(x, y) >= threshold)
							return bb - y;
					}
				}
				return 0;

			case ShadowSide::Bottom:
				for (int y = bb - 1; y >= t; --y)
				{
					for (int x = l; x < rr; ++x)
					{
						if (alphaAt(x, y) >= threshold)
							return (y - t) + 1;
					}
				}
				return 0;
			}
			return 0;
		}

		// Отрисовка горизонтальной полосы тени (SHADOW_TOP / SHADOW_BOTTOM) с точным
		// выравниванием угловых сегментов относительно [winL, winR]:
		//  • левый угловой сегмент [nomL - srcL .. nomL] -> [winL - dstL .. winL];
		//  • центральная полоса [nomL .. sw - nomR] -> [winL .. winR] (9-grid с остаточными 3601);
		//  • правый угловой сегмент [sw - nomR .. sw - nomR + srcR] -> [winR .. winR + dstR].
		// При 1:1 (srcL == dstL == nomL, srcR == dstR == nomR) попиксельно совпадает с uDWM.
		HRESULT DrawHorizontalShadowStrip(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			const RECT& srcStrip,
			const ThemeMargins& stripSizing,
			int nomL,
			int nomR,
			int srcL,
			int srcR,
			int dstL,
			int dstR,
			int winL,
			int winR,
			int dstY,
			int dstH) noexcept
		{
			const int sw = RectWidth(srcStrip);
			const int sh = RectHeight(srcStrip);
			const int winW = winR - winL;
			if (sw <= 0 || sh <= 0 || dstH <= 0 || winW <= 0)
				return S_OK;

			if (nomL + nomR < sw)
			{
				if (srcL > 0 && dstL > 0)
				{
					const RECT leftSrc{
						srcStrip.left + MaxInt(0, nomL - srcL),
						srcStrip.top,
						srcStrip.left + nomL,
						srcStrip.bottom
					};
					RETURN_IF_FAILED(BlitStretch(
						preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
						leftSrc, winL - dstL, dstY, dstL, dstH));
				}

				const RECT midSrc{
					srcStrip.left + nomL,
					srcStrip.top,
					srcStrip.right - nomR,
					srcStrip.bottom
				};
				const ThemeMargins midMargins{
					MaxInt(0, stripSizing.cxLeftWidth - nomL),
					MaxInt(0, stripSizing.cxRightWidth - nomR),
					stripSizing.cyTopHeight,
					stripSizing.cyBottomHeight
				};
				RETURN_IF_FAILED(BlitNineGrid(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					midSrc, midMargins, winL, dstY, winW, dstH));

				if (srcR > 0 && dstR > 0)
				{
					const RECT rightSrc{
						srcStrip.right - nomR,
						srcStrip.top,
						MinInt(srcStrip.right, srcStrip.right - nomR + srcR),
						srcStrip.bottom
					};
					RETURN_IF_FAILED(BlitStretch(
						preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
						rightSrc, winR, dstY, dstR, dstH));
				}
				return S_OK;
			}

			return BlitNineGrid(
				preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
				srcStrip, stripSizing,
				winL - dstL, dstY, winW + dstL + dstR, dstH);
		}

		// Отрисовка 4 частей тени окна по алгоритму uDWM (CTopLevelWindow::UpdatePinnedParts):
		//  • SHADOW_LEFT  (32) — [winL - dstL, winT, winL, winB];
		//  • SHADOW_RIGHT (34) — [winR, winT, winR + dstR, winB];
		//  • SHADOW_TOP   (47) — [winL - dstL, winT - dstT, winR + dstR, winT];
		//  • SHADOW_BOT   (2)  — [winL - dstL, winB, winR + dstR, winB + dstB].
		// Когда хватает места (use >= vis), тень рисуется 1:1 по номинальному размеру
		// (невидимое поле за границей холста мягко отсекается в BlitStretch).
		// На тесных contained-холстах видимая полоса тени плавно сжимается
		// в отведённый отступ без обрыва градиента.
		HRESULT DrawWindowShadows(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			const MarginsMap& margins,
			const std::optional<ResolvedPart>& shLeftPart,
			const std::optional<ResolvedPart>& shRightPart,
			const std::optional<ResolvedPart>& shTopPart,
			const std::optional<ResolvedPart>& shBotPart,
			const RECT& shLeftRect,
			const RECT& shRightRect,
			const RECT& shTopRect,
			const RECT& shBotRect,
			int visL,
			int visR,
			int visT,
			int visB,
			int useL,
			int useR,
			int useT,
			int useB,
			int winL,
			int winT,
			int winR,
			int winB) noexcept
		{
			const int winH = winB - winT;
			if (winR <= winL || winH <= 0)
				return S_OK;

			const int nomL = RectWidth(shLeftRect);
			const int nomR = RectWidth(shRightRect);
			const int nomT = RectHeight(shTopRect);
			const int nomB = RectHeight(shBotRect);

			const auto resolveSide = [](int nom, int vis, int use, int& outSrc, int& outDst) noexcept
			{
				if (nom <= 0 || vis <= 0 || use <= 0)
				{
					outSrc = 0;
					outDst = 0;
					return;
				}
				if (use >= vis)
				{
					outSrc = nom;
					outDst = nom;
				}
				else
				{
					outSrc = vis;
					outDst = use;
				}
			};

			int srcL{}, dstL{}, srcR{}, dstR{}, srcT{}, dstT{}, srcB{}, dstB{};
			resolveSide(nomL, visL, useL, srcL, dstL);
			resolveSide(nomR, visR, useR, srcR, dstR);
			resolveSide(nomT, visT, useT, srcT, dstT);
			resolveSide(nomB, visB, useB, srcB, dstB);

			if (dstL > 0 && shLeftPart && RectHeight(shLeftRect) > 0)
			{
				const ThemeMargins m = GetMarginsOrZero(margins, shLeftPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS);
				const RECT sr{ shLeftRect.right - srcL, shLeftRect.top, shLeftRect.right, shLeftRect.bottom };
				RETURN_IF_FAILED(BlitNineGrid(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					sr, m, winL - dstL, winT, dstL, winH));
			}

			if (dstR > 0 && shRightPart && RectHeight(shRightRect) > 0)
			{
				const ThemeMargins m = GetMarginsOrZero(margins, shRightPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS);
				const RECT sr{ shRightRect.left, shRightRect.top, shRightRect.left + srcR, shRightRect.bottom };
				RETURN_IF_FAILED(BlitNineGrid(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					sr, m, winR, winT, dstR, winH));
			}

			if (dstT > 0 && shTopPart && RectWidth(shTopRect) > 0)
			{
				const ThemeMargins m = GetMarginsOrZero(margins, shTopPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS);
				const RECT sr{ shTopRect.left, shTopRect.bottom - srcT, shTopRect.right, shTopRect.bottom };
				RETURN_IF_FAILED(DrawHorizontalShadowStrip(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					sr, m, nomL, nomR, srcL, srcR, dstL, dstR,
					winL, winR, winT - dstT, dstT));
			}

			if (dstB > 0 && shBotPart && RectWidth(shBotRect) > 0)
			{
				const ThemeMargins m = GetMarginsOrZero(margins, shBotPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS);
				const RECT sr{ shBotRect.left, shBotRect.top, shBotRect.right, shBotRect.top + srcB };
				RETURN_IF_FAILED(DrawHorizontalShadowStrip(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					sr, m, nomL, nomR, srcL, srcR, dstL, dstR,
					winL, winR, winB, dstB));
			}

			return S_OK;
		}

		// Отрисовка горизонтальной полосы рамки (TOPFRAME или FRAMEBOTTOM) по uDWM
		// GetNCAreaHorizontalStripHelper: разбиение по cxCap на левый угол, центр и правый угол.
		HRESULT DrawHorizontalFrameStrip(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			const RECT& stripRect,
			const ThemeMargins& stripSizing,
			const ThemeMargins& leftSizing,
			const ThemeMargins& rightSizing,
			int cxCap,
			int cxLeft,
			int cxRight,
			int winL,
			int winR,
			int dstY,
			int dstH) noexcept
		{
			const int sw = RectWidth(stripRect);
			const int sh = RectHeight(stripRect);
			const int winW = winR - winL;
			if (sw <= 0 || sh <= 0 || dstH <= 0 || winW <= 0)
				return S_OK;

			if (cxCap > 0 && cxCap * 2 < sw)
			{
				const ThemeMargins leftCornerMargins{
					leftSizing.cxLeftWidth,
					leftSizing.cxRightWidth,
					stripSizing.cyTopHeight,
					stripSizing.cyBottomHeight
				};
				const RECT srcLeft{ stripRect.left, stripRect.top, stripRect.left + cxCap, stripRect.bottom };
				RETURN_IF_FAILED(BlitNineGrid(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					srcLeft, leftCornerMargins, winL, dstY, cxLeft, dstH));

				const int midSrcW = sw - 2 * cxCap;
				const int midDstW = winW - cxLeft - cxRight;
				if (midSrcW > 0 && midDstW > 0)
				{
					const ThemeMargins midMargins{
						MaxInt(0, stripSizing.cxLeftWidth - cxCap),
						MaxInt(0, stripSizing.cxRightWidth - cxCap),
						stripSizing.cyTopHeight,
						stripSizing.cyBottomHeight
					};
					const RECT srcMid{
						stripRect.left + cxCap,
						stripRect.top,
						stripRect.right - cxCap,
						stripRect.bottom
					};
					RETURN_IF_FAILED(BlitNineGrid(
						preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
						srcMid, midMargins, winL + cxLeft, dstY, midDstW, dstH));
				}

				const ThemeMargins rightCornerMargins{
					rightSizing.cxLeftWidth,
					rightSizing.cxRightWidth,
					stripSizing.cyTopHeight,
					stripSizing.cyBottomHeight
				};
				const RECT srcRight{ stripRect.right - cxCap, stripRect.top, stripRect.right, stripRect.bottom };
				RETURN_IF_FAILED(BlitNineGrid(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					srcRight, rightCornerMargins, winR - cxRight, dstY, cxRight, dstH));
			}
			else
			{
				RETURN_IF_FAILED(BlitNineGrid(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					stripRect, stripSizing, winL, dstY, winW, dstH));
			}

			return S_OK;
		}

		// Отрисовка полной замкнутой рамки окна по алгоритму uDWM (CTopLevelWindow::GetNCAreaHelper +
		// GetNCAreaHorizontalStripHelper + UpdatePinnedParts):
		//  • TOPFRAME (46 / fallback 44) и FRAMEBOTTOM (1) режутся по cxCap = TOPFRAME.3602.cxLeftWidth
		//    на 3 части (левый угол, центральная полоса, правый угол);
		//  • углы используют горизонтальные 3601 из FRAMELEFT/FRAMERIGHT и вертикальные
		//    3601 из TOPFRAME/FRAMEBOTTOM;
		//  • центральные полосы используют остаточные горизонтальные 3601 max(0, strip.3601 - cxCap);
		//  • между заголовком и нижней рамкой рисуются FRAMELEFT (31) и FRAMERIGHT (33).
		HRESULT DrawFrameChrome(
			IWICBitmap* preview,
			const BYTE* atlasBuffer,
			UINT atlasWidth,
			UINT atlasHeight,
			UINT atlasStride,
			const RECT& topRect,
			const RECT& leftRect,
			const RECT& rightRect,
			const RECT& botRect,
			const ThemeMargins& topSizing,
			const ThemeMargins& leftSizing,
			const ThemeMargins& rightSizing,
			const ThemeMargins& botSizing,
			int cxCapTop,
			int cxCapBot,
			int cxLeft,
			int cxRight,
			int winL,
			int winT,
			int winR,
			int winB,
			int captionHeight,
			int cyBottom) noexcept
		{
			RETURN_IF_FAILED(DrawHorizontalFrameStrip(
				preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
				topRect, topSizing, leftSizing, rightSizing,
				cxCapTop, cxLeft, cxRight,
				winL, winR, winT, captionHeight));

			const int bodyHeight = (winB - winT) - captionHeight - cyBottom;
			if (bodyHeight > 0)
			{
				if (RectWidth(leftRect) > 0 && RectHeight(leftRect) > 0)
				{
					RETURN_IF_FAILED(BlitNineGrid(
						preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
						leftRect, leftSizing, winL, winT + captionHeight, cxLeft, bodyHeight));
				}
				if (RectWidth(rightRect) > 0 && RectHeight(rightRect) > 0)
				{
					RETURN_IF_FAILED(BlitNineGrid(
						preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
						rightRect, rightSizing, winR - cxRight, winT + captionHeight, cxRight, bodyHeight));
				}
			}

			if (cyBottom > 0)
			{
				RETURN_IF_FAILED(DrawHorizontalFrameStrip(
					preview, atlasBuffer, atlasWidth, atlasHeight, atlasStride,
					botRect, botSizing, leftSizing, rightSizing,
					cxCapBot, cxLeft, cxRight,
					winL, winR, winB - cyBottom, cyBottom));
			}

			return S_OK;
		}

		// PNG-ресурс отражения «стекла» в OpenGlass.dll (тип "PNG", id 102).
		constexpr int kReflectionResId = 102;

		// Грузим PNG 102 из OpenGlass.dll в 32bpp PBGRA-буфер. Картинка ссылается на
		// память ресурса напрямую (InitializeFromMemory не копирует), поэтому CopyPixels
		// обязан отработать до FreeLibrary — он внутри этой же функции, всё ок.
		HRESULT LoadReflectionPixels(
			IWICImagingFactory* wicFactory,
			LPCWSTR dllPath,
			std::unique_ptr<BYTE[]>& outBuffer,
			UINT& outWidth,
			UINT& outHeight,
			UINT& outStride) noexcept
		{
			if (!wicFactory || !dllPath || !*dllPath)
				return E_INVALIDARG;

			const HMODULE module = LoadLibraryExW(
				dllPath, nullptr,
				LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
			if (!module)
				return HRESULT_FROM_WIN32(GetLastError());
			const auto freeModule = wil::scope_exit([module] { FreeLibrary(module); });

			const HRSRC resInfo = FindResourceW(
				module, MAKEINTRESOURCEW(kReflectionResId), L"PNG");
			if (!resInfo)
				return HRESULT_FROM_WIN32(GetLastError());

			const HGLOBAL resData = LoadResource(module, resInfo);
			if (!resData)
				return HRESULT_FROM_WIN32(GetLastError());

			const DWORD resSize = SizeofResource(module, resInfo);
			void* const resPtr = LockResource(resData);
			if (!resPtr || resSize == 0)
				return E_FAIL;

			wil::com_ptr<IWICStream> stream;
			RETURN_IF_FAILED(wicFactory->CreateStream(stream.put()));
			RETURN_IF_FAILED(stream->InitializeFromMemory(
				static_cast<BYTE*>(resPtr), resSize));

			wil::com_ptr<IWICBitmapDecoder> decoder;
			RETURN_IF_FAILED(wicFactory->CreateDecoderFromStream(
				stream.get(), nullptr, WICDecodeMetadataCacheOnDemand, decoder.put()));

			wil::com_ptr<IWICBitmapFrameDecode> frame;
			RETURN_IF_FAILED(decoder->GetFrame(0, frame.put()));

			wil::com_ptr<IWICFormatConverter> converter;
			RETURN_IF_FAILED(wicFactory->CreateFormatConverter(converter.put()));
			RETURN_IF_FAILED(converter->Initialize(
				frame.get(), GUID_WICPixelFormat32bppPBGRA,
				WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom));

			UINT w{}, h{};
			RETURN_IF_FAILED(converter->GetSize(&w, &h));
			if (w == 0 || h == 0)
				return E_FAIL;

			const UINT stride = w * 4;
			const auto bufferSize = static_cast<size_t>(stride) * h;
			std::unique_ptr<BYTE[]> buffer(new BYTE[bufferSize]);

			WICRect rc{ 0, 0, static_cast<INT>(w), static_cast<INT>(h) };
			RETURN_IF_FAILED(converter->CopyPixels(
				&rc, stride, static_cast<UINT>(bufferSize), buffer.get()));

			outBuffer = std::move(buffer);
			outWidth = w;
			outHeight = h;
			outStride = stride;
			return S_OK;
		}

		// Декод произвольных байтов изображения (PNG/др. контейнер) через WIC в
		// независимый 32bpp PBGRA IWICBitmap. WICBitmapCacheOnLoad копирует пиксели,
		// поэтому результат безопасен после освобождения исходной памяти (ресурс/стрим темы).
		HRESULT DecodeImageBytes(
			IWICImagingFactory* wicFactory,
			const BYTE* data,
			DWORD size,
			IWICBitmap** outBitmap) noexcept
		{
			if (!wicFactory || !data || size == 0 || !outBitmap)
				return E_INVALIDARG;

			wil::com_ptr<IWICStream> stream;
			RETURN_IF_FAILED(wicFactory->CreateStream(stream.put()));
			RETURN_IF_FAILED(stream->InitializeFromMemory(const_cast<BYTE*>(data), size));

			wil::com_ptr<IWICBitmapDecoder> decoder;
			RETURN_IF_FAILED(wicFactory->CreateDecoderFromStream(
				stream.get(), nullptr, WICDecodeMetadataCacheOnDemand, decoder.put()));

			wil::com_ptr<IWICBitmapFrameDecode> frame;
			RETURN_IF_FAILED(decoder->GetFrame(0, frame.put()));

			wil::com_ptr<IWICFormatConverter> converter;
			RETURN_IF_FAILED(wicFactory->CreateFormatConverter(converter.put()));
			RETURN_IF_FAILED(converter->Initialize(
				frame.get(), GUID_WICPixelFormat32bppPBGRA,
				WICBitmapDitherTypeNone, nullptr, 0.0, WICBitmapPaletteTypeCustom));

			wil::com_ptr<IWICBitmap> bitmap;
			RETURN_IF_FAILED(wicFactory->CreateBitmapFromSource(
				converter.get(), WICBitmapCacheOnLoad, bitmap.put()));

			*outBitmap = bitmap.detach();
			return S_OK;
		}

		// Извлечение ресурса-изображения из DLL (data-file) в независимый IWICBitmap.
		// resType: строковый тип ресурса ("PNG") либо целочисленный в форме "#10"
		// (RT_RCDATA) — FindResourceW поддерживает '#'-нотацию.
		HRESULT DecodeResourceToBitmap(
			IWICImagingFactory* wicFactory,
			LPCWSTR dllPath,
			UINT resId,
			LPCWSTR resType,
			IWICBitmap** outBitmap) noexcept
		{
			if (!wicFactory || !dllPath || !*dllPath || !resType || !outBitmap)
				return E_INVALIDARG;

			const HMODULE module = LoadLibraryExW(
				dllPath, nullptr,
				LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_AS_IMAGE_RESOURCE);
			if (!module)
				return HRESULT_FROM_WIN32(GetLastError());
			const auto freeModule = wil::scope_exit([module] { FreeLibrary(module); });

			const HRSRC resInfo = FindResourceW(module, MAKEINTRESOURCEW(resId), resType);
			if (!resInfo)
				return HRESULT_FROM_WIN32(GetLastError());

			const HGLOBAL resData = LoadResource(module, resInfo);
			if (!resData)
				return HRESULT_FROM_WIN32(GetLastError());

			const DWORD resSize = SizeofResource(module, resInfo);
			void* const resPtr = LockResource(resData);
			if (!resPtr || resSize == 0)
				return E_FAIL;

			return DecodeImageBytes(wicFactory, static_cast<const BYTE*>(resPtr), resSize, outBitmap);
		}

		// COM-инициализация, устойчивая к уже поднятому апартаменту. Вызывается из STA
		// (UI-поток C#) и MTA (Task.Run): wil::CoInitializeEx() кидает RPC_E_CHANGED_MODE
		// в STA → весь экспорт падал в E_FAIL. WIC работает в любом апартаменте, поэтому
		// при RPC_E_CHANGED_MODE просто не трогаем чужую инициализацию.
		[[nodiscard]] auto EnsureComInitialized() noexcept
		{
			const HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
			const bool shouldUninit = SUCCEEDED(hr);
			return wil::scope_exit([shouldUninit]() noexcept
			{
				if (shouldUninit)
					CoUninitialize();
			});
		}
	}

	HRESULT ParseLayoutFile(LPCWSTR layoutPath, RectMap& outRects, MarginsMap& outMargins) noexcept
	{
		{
			WCHAR pathBuffer[512]{};
			swprintf_s(pathBuffer, L"ParseLayout start: %s", layoutPath ? layoutPath : L"<null>");
			LogNative(pathBuffer);
		}

		outRects.clear();
		outMargins.clear();

		FILE* file{};
		const auto err = _wfopen_s(&file, layoutPath, L"r");
		if (err != 0 || !file)
			return HRESULT_FROM_WIN32(err != 0 ? err : ERROR_FILE_NOT_FOUND);

		const auto closeFile = wil::scope_exit([file] { fclose(file); });

		// RS1-атласы (RS1Compatibility=1) используют сдвинутую нумерацию: part ID > 10
		// больше на 1, чем в схеме win10. Приводим к единой схеме (как OpenGlass).
		bool rs1Compat = false;

		WCHAR lineBuffer[512]{};
		while (!feof(file))
		{
			if (!fgetws(lineBuffer, static_cast<int>(std::size(lineBuffer)), file))
				break;

			const WCHAR* line = lineBuffer;
			while (*line == L' ' || *line == L'\t')
				++line;

			if (*line == L'#' || *line == L'\n' || *line == L'\r' || *line == L'\0')
				continue;

			if (_wcsnicmp(line, L"RS1Compatibility", 16) == 0)
			{
				const WCHAR* eq = wcschr(line + 16, L'=');
				int value{};
				if (eq && swscanf_s(eq + 1, L"%d", &value) == 1 && value != 0)
					rs1Compat = true;
				continue;
			}

			int partId{}, stateId{}, propId{};
			int v0{}, v1{}, v2{}, v3{};

			const auto scanned = swscanf_s(
				line,
				L"%d ;%d ;%d =%d ,%d ,%d ,%d",
				&partId,
				&stateId,
				&propId,
				&v0,
				&v1,
				&v2,
				&v3
			);

			if (scanned != 7)
				continue;

			if (rs1Compat && partId > 10)
				--partId;

			if (propId == TMT_ATLASRECT)
			{
				const auto key = MakeLayoutKey(partId, stateId, propId);
				outRects[key] = RECT{ v0, v1, v2, v3 };
			}
			else if (propId == TMT_SIZINGMARGINS || propId == TMT_CONTENTMARGINS)
			{
				const auto key = MakeLayoutKey(partId, stateId, propId);
				outMargins[key] = ThemeMargins{ v0, v1, v2, v3 };
			}
		}

		if (outRects.empty())
		{
			LogNative(L"ParseLayout failed: no atlas rects");
			return E_FAIL;
		}

		{
			WCHAR summary[128]{};
			swprintf_s(summary, L"ParseLayout ok: rects=%zu margins=%zu", outRects.size(), outMargins.size());
			LogNative(summary);
		}

		return S_OK;
	}

	HRESULT LoadAtlasBitmap(
		IWICImagingFactory* wicFactory,
		LPCWSTR atlasPath,
		IWICBitmapSource** outBitmap,
		UINT* outWidth,
		UINT* outHeight) noexcept
	{
		if (!wicFactory || !atlasPath || !outBitmap)
			return E_POINTER;

		wil::com_ptr<IWICBitmapDecoder> decoder;
		RETURN_IF_FAILED(wicFactory->CreateDecoderFromFilename(
			atlasPath,
			nullptr,
			GENERIC_READ,
			WICDecodeMetadataCacheOnDemand,
			decoder.put()
		));

		wil::com_ptr<IWICBitmapFrameDecode> frame;
		RETURN_IF_FAILED(decoder->GetFrame(0, frame.put()));

		if (outWidth && outHeight)
			RETURN_IF_FAILED(frame->GetSize(outWidth, outHeight));

		wil::com_ptr<IWICFormatConverter> converter;
		RETURN_IF_FAILED(wicFactory->CreateFormatConverter(converter.put()));

		RETURN_IF_FAILED(converter->Initialize(
			frame.get(),
			GUID_WICPixelFormat32bppPBGRA,
			WICBitmapDitherTypeNone,
			nullptr,
			0.0,
			WICBitmapPaletteTypeCustom
		));

		*outBitmap = converter.detach();
		return S_OK;
	}

	HRESULT CompositePreview(
		IWICImagingFactory* wicFactory,
		IWICBitmapSource* atlasBitmap,
		const RectMap& rects,
		const MarginsMap& margins,
		UINT targetWidth,
		UINT targetHeight,
		LPCWSTR reflectionDllPath,
		UINT reflectionAlphaPercent,
		IWICBitmap** outPreview,
		bool shadowsOutsideTarget,
		ThemeMargins* outShadowInsets) noexcept
	{
		if (!wicFactory || !atlasBitmap || !outPreview)
			return E_POINTER;

		if (targetWidth == 0 || targetHeight == 0)
			return E_INVALIDARG;

		static_cast<void>(ActiveFrameOnly);

		UINT atlasWidth{}, atlasHeight{};
		RETURN_IF_FAILED(atlasBitmap->GetSize(&atlasWidth, &atlasHeight));
		if (atlasWidth == 0 || atlasHeight == 0)
			return E_FAIL;

		const UINT atlasStride = atlasWidth * 4;
		const UINT atlasBufferSize = atlasStride * atlasHeight;
		std::unique_ptr<BYTE[]> atlasBuffer(new BYTE[atlasBufferSize]);

		WICRect atlasRect{ 0, 0, static_cast<INT>(atlasWidth), static_cast<INT>(atlasHeight) };
		RETURN_IF_FAILED(atlasBitmap->CopyPixels(&atlasRect, atlasStride, atlasBufferSize, atlasBuffer.get()));

		// Спецификации кнопок заголовка слева направо: MIN, MAX, CLOSE.
		// В DWMWindow (uDWM CreateNCButtons / UpdateButtonVisuals):
		//   part 5 — фон крайней левой кнопки группы (скруглённый левый торец: MIN);
		//   part 3 — фон средней кнопки группы (плоский с обеих сторон: MAX);
		//   part 7 — фон крайней правой кнопки (CLOSE).
		struct CaptionButtonSpec
		{
			std::initializer_list<int> bgPartIds;
			std::initializer_list<int> glyphPartIds;
		};

		const CaptionButtonSpec buttonSpecs[] = {
			{ { DWMW_MAXBUTTON, DWMW_MAXBUTTON_ALT, DWMW_MAXBUTTON_INACTIVE },
			  { DWMW_GLYPH_MIN96, DWMW_GLYPH_MIN120, DWMW_GLYPH_MIN144, DWMW_GLYPH_MIN192 } },
			{ { DWMW_MINBUTTON, DWMW_MINBUTTON_ALT, DWMW_MINBUTTON_INACTIVE },
			  { DWMW_GLYPH_MAX96, DWMW_GLYPH_MAX120, DWMW_GLYPH_MAX144, DWMW_GLYPH_MAX192 } },
			{ { DWMW_CLOSEBUTTON, DWMW_CLOSEBUTTON_ALT, DWMW_CLOSEBUTTON_INACTIVE, DWMW_CLOSEBUTTON_MAX },
			  { DWMW_GLYPH_CLOSE96, DWMW_GLYPH_CLOSE120, DWMW_GLYPH_CLOSE144, DWMW_GLYPH_CLOSE192 } },
		};

		constexpr int kButtonCount = 3;
		constexpr int kDwmCaptionHeight = 30;
		constexpr int kDwmButtonWidth = 46;
		constexpr int kMinWindowBodyHeight = 14;
		constexpr int kMinLeftTitlebarSpace = 16;
		// Единый базовый отступ под тени всех 12 встроенных атласов (включая Windows 10 и Rounded Corners):
		// сохраняет одинаковый габарит импровизированного окна (170×66 на холсте 204×100) во всей сетке карточек.
		constexpr int kBaselineShadowL = 15;
		constexpr int kBaselineShadowR = 19;
		constexpr int kBaselineShadowT = 14;
		constexpr int kBaselineShadowB = 20;
		// Верхняя граница выносной тени (защита от повреждённых сторонних layout-файлов).
		constexpr int kMaxOverflowShadow = 64;

		// Резолв частей рамки и теней заранее: от их размеров зависят отступы окна и теней.
		const auto topPart = ResolveFirstPart(rects, { DWMW_FRAMETOP_ACTIVE, DWMW_FRAMETOP_INACTIVE });
		const auto leftPart = ResolveFirstPart(rects, { DWMW_FRAMELEFT });
		const auto rightPart = ResolveFirstPart(rects, { DWMW_FRAMERIGHT });
		const auto botPart = ResolveFirstPart(rects, { DWMW_FRAMEBOTTOM });

		const auto shLeftPart = ResolveFirstPart(rects, { DWMW_SHADOW_LEFT });
		const auto shRightPart = ResolveFirstPart(rects, { DWMW_SHADOW_RIGHT });
		const auto shTopPart = ResolveFirstPart(rects, { DWMW_SHADOW_TOP });
		const auto shBotPart = ResolveFirstPart(rects, { DWMW_SHADOW_BOTTOM });

		const ThemeMargins topSizing = topPart
			? GetMarginsOrZero(margins, topPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS)
			: ThemeMargins{};
		const ThemeMargins topContent = topPart
			? GetMarginsOrZero(margins, topPart->partId, STATE_NORMAL, TMT_CONTENTMARGINS)
			: ThemeMargins{};
		const ThemeMargins leftSizing = leftPart
			? GetMarginsOrZero(margins, leftPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS)
			: ThemeMargins{};
		const ThemeMargins rightSizing = rightPart
			? GetMarginsOrZero(margins, rightPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS)
			: ThemeMargins{};
		const ThemeMargins botSizing = botPart
			? GetMarginsOrZero(margins, botPart->partId, STATE_NORMAL, TMT_SIZINGMARGINS)
			: ThemeMargins{};

		const RECT topRect = topPart ? GetAtlasStateRect(topPart->rect, kFrameStateCount, 0) : RECT{};
		const RECT leftRect = leftPart ? GetAtlasStateRect(leftPart->rect, kFrameStateCount, 0) : RECT{};
		const RECT rightRect = rightPart ? GetAtlasStateRect(rightPart->rect, kFrameStateCount, 0) : RECT{};
		const RECT botRect = botPart ? GetAtlasStateRect(botPart->rect, kFrameStateCount, 0) : RECT{};

		const RECT shLeftRect = shLeftPart ? GetAtlasStateRect(shLeftPart->rect, kFrameStateCount, 0) : RECT{};
		const RECT shRightRect = shRightPart ? GetAtlasStateRect(shRightPart->rect, kFrameStateCount, 0) : RECT{};
		const RECT shTopRect = shTopPart ? GetAtlasStateRect(shTopPart->rect, kFrameStateCount, 0) : RECT{};
		const RECT shBotRect = shBotPart ? GetAtlasStateRect(shBotPart->rect, kFrameStateCount, 0) : RECT{};

		const int nomL = RectWidth(shLeftRect);
		const int nomR = RectWidth(shRightRect);
		const auto measureHorizontalCornerExtent = [&](const RECT& strip, ShadowSide side) noexcept -> int
		{
			const int sw = RectWidth(strip);
			if (sw <= 0 || RectHeight(strip) <= 0 || nomL + nomR >= sw)
				return 0;
			if (side == ShadowSide::Left)
			{
				if (nomL <= 0)
					return 0;
				const RECT corner{ strip.left, strip.top, strip.left + nomL, strip.bottom };
				return MeasureShadowVisibleExtent(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, corner, ShadowSide::Left);
			}
			if (side == ShadowSide::Right)
			{
				if (nomR <= 0)
					return 0;
				const RECT corner{ strip.right - nomR, strip.top, strip.right, strip.bottom };
				return MeasureShadowVisibleExtent(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, corner, ShadowSide::Right);
			}
			return 0;
		};

		// Учитываем и боковые полосы SHADOW_LEFT/RIGHT, и угловые сегменты SHADOW_TOP/BOTTOM,
		// чтобы выносные горизонтальные тени никогда не подрезались по краям выходного холста.
		const int visL = MaxInt(
			MeasureShadowVisibleExtent(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, shLeftRect, ShadowSide::Left),
			MaxInt(
				measureHorizontalCornerExtent(shTopRect, ShadowSide::Left),
				measureHorizontalCornerExtent(shBotRect, ShadowSide::Left)));
		const int visR = MaxInt(
			MeasureShadowVisibleExtent(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, shRightRect, ShadowSide::Right),
			MaxInt(
				measureHorizontalCornerExtent(shTopRect, ShadowSide::Right),
				measureHorizontalCornerExtent(shBotRect, ShadowSide::Right)));
		const int visT = MeasureShadowVisibleExtent(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, shTopRect, ShadowSide::Top);
		const int visB = MeasureShadowVisibleExtent(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, shBotRect, ShadowSide::Bottom);
		const bool hasAnyShadow = (visL > 0) || (visR > 0) || (visT > 0) || (visB > 0);

		const int rawLeftW = RectWidth(leftRect) > 0
			? RectWidth(leftRect)
			: (topContent.cxLeftWidth > 0 ? topContent.cxLeftWidth : 6);
		const int rawRightW = RectWidth(rightRect) > 0 ? RectWidth(rightRect) : rawLeftW;
		const int rawBotH = RectHeight(botRect) > 0 ? RectHeight(botRect) : 0;

		int useL{};
		int useR{};
		int useT{};
		int useB{};
		int outWidth{};
		int outHeight{};
		int winL{};
		int winR{};
		int winT{};
		int winB{};

		if (shadowsOutsideTarget)
		{
			// Каскадное превью «Стилизации»: targetWidth×targetHeight — габарит самого
			// прямоугольника окна без теней, а реальные 1:1 тени выходят за его пределы.
			useL = hasAnyShadow ? ClampInt(visL, 0, kMaxOverflowShadow) : 0;
			useR = hasAnyShadow ? ClampInt(visR, 0, kMaxOverflowShadow) : 0;
			useT = hasAnyShadow ? ClampInt(visT, 0, kMaxOverflowShadow) : 0;
			useB = hasAnyShadow ? ClampInt(visB, 0, kMaxOverflowShadow) : 0;

			winL = useL;
			winT = useT;
			winR = useL + static_cast<int>(targetWidth);
			winB = useT + static_cast<int>(targetHeight);
			outWidth = winR + useR;
			outHeight = winB + useB;
		}
		else
		{
			outWidth = static_cast<int>(targetWidth);
			outHeight = static_cast<int>(targetHeight);

			const int desL = hasAnyShadow ? MaxInt(kBaselineShadowL, visL) : 0;
			const int desR = hasAnyShadow ? MaxInt(kBaselineShadowR, visR) : 0;
			const int desT = hasAnyShadow ? MaxInt(kBaselineShadowT, visT) : 0;
			const int desB = hasAnyShadow ? MaxInt(kBaselineShadowB, visB) : 0;

			// Сохраняем масштаб 1:1 реального окна Windows 10/11 (заголовок 30 px, кнопки 46 px,
			// видимое тело окна и нижняя рамка), размещая все части включая тени внутри [outWidth×outHeight].
			const int minWinW = MinInt(
				outWidth,
				kButtonCount * kDwmButtonWidth + MaxInt(4, rawRightW - 2) + rawLeftW + kMinLeftTitlebarSpace);
			const int minWinH = MinInt(
				outHeight,
				kDwmCaptionHeight + kMinWindowBodyHeight + rawBotH);

			useL = desL;
			useR = desR;
			const int availShadowH = MaxInt(0, outWidth - minWinW);
			if (desL + desR > availShadowH && (desL + desR) > 0)
			{
				const double sc = static_cast<double>(availShadowH) / static_cast<double>(desL + desR);
				useL = static_cast<int>(std::lround(static_cast<double>(desL) * sc));
				useR = MaxInt(0, availShadowH - useL);
			}

			useT = desT;
			useB = desB;
			const int availShadowV = MaxInt(0, outHeight - minWinH);
			if (desT + desB > availShadowV && (desT + desB) > 0)
			{
				const double sc = static_cast<double>(availShadowV) / static_cast<double>(desT + desB);
				useT = static_cast<int>(std::lround(static_cast<double>(desT) * sc));
				useB = MaxInt(0, availShadowV - useT);
			}

			winL = useL;
			winR = outWidth - useR;
			winT = useT;
			winB = outHeight - useB;
		}

		if (outWidth <= 0 || outHeight <= 0)
			return E_INVALIDARG;

		const int winW = MaxInt(1, winR - winL);
		const int winH = MaxInt(1, winB - winT);

		const int maxSideW = MaxInt(1, winW / 4);
		const int cxLeft = ClampInt(rawLeftW, 1, maxSideW);
		const int cxRight = ClampInt(rawRightW, 1, maxSideW);
		const int captionHeight = MinInt(kDwmCaptionHeight, winH);
		const int cyBottom = ClampInt(rawBotH, 0, MaxInt(0, winH - captionHeight));

		const int topW = RectWidth(topRect);
		int cxCapTop = topContent.cxLeftWidth > 0 ? topContent.cxLeftWidth : MinInt(cxLeft, topW / 3);
		if (cxCapTop * 2 >= topW)
			cxCapTop = MaxInt(0, (topW - 1) / 2);

		const int botW = RectWidth(botRect);
		int cxCapBot = cxCapTop;
		if (cxCapBot * 2 >= botW)
			cxCapBot = MaxInt(0, (botW - 1) / 2);

		const CornerCutMask tlMask = (topW > 0)
			? DetectRoundedCornerShadowCuts(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, topRect, false, false)
			: CornerCutMask{};
		const CornerCutMask trMask = (topW > 0)
			? DetectRoundedCornerShadowCuts(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, topRect, true, false)
			: CornerCutMask{};
		const CornerCutMask blMask = (botW > 0 && cyBottom > 0)
			? DetectRoundedCornerShadowCuts(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, botRect, false, true)
			: CornerCutMask{};
		const CornerCutMask brMask = (botW > 0 && cyBottom > 0)
			? DetectRoundedCornerShadowCuts(atlasBuffer.get(), atlasWidth, atlasHeight, atlasStride, botRect, true, true)
			: CornerCutMask{};

		wil::com_ptr<IWICBitmap> preview;
		RETURN_IF_FAILED(wicFactory->CreateBitmap(
			static_cast<UINT>(outWidth),
			static_cast<UINT>(outHeight),
			GUID_WICPixelFormat32bppPBGRA,
			WICBitmapCacheOnDemand,
			preview.put()
		));

		{
			WICRect lockRect{ 0, 0, outWidth, outHeight };
			wil::com_ptr<IWICBitmapLock> lock;
			RETURN_IF_FAILED(preview->Lock(&lockRect, WICBitmapLockWrite, lock.put()));

			UINT bufferSize{};
			BYTE* buffer{};
			RETURN_IF_FAILED(lock->GetDataPointer(&bufferSize, &buffer));
			ZeroMemory(buffer, bufferSize);
		}

		// ПЕРВЫЙ СЛОЙ (только для плиток коллекции, reflectionAlphaPercent > 0):
		//  • полупрозрачная подложка стекла (#59AECCE6) строго внутри [winL..winR, winT..winB];
		//  • отражение «стекла» из OpenGlass.dll (PNG 102) 1:1 в ту же область окна;
		//  • обрезка скруглённых уголков подложки и отражения до рисования тени/рамки,
		//    чтобы стекло никогда не проступало за скруглённой дугой под внешней тенью.
		if (reflectionAlphaPercent > 0)
		{
			RETURN_IF_FAILED(FillGlassSubstrate(preview.get(), winL, winT, winR, winB));

			if (reflectionDllPath && *reflectionDllPath)
			{
				std::unique_ptr<BYTE[]> reflBuffer;
				UINT reflW{}, reflH{}, reflStride{};
				const HRESULT reflHr = LoadReflectionPixels(
					wicFactory, reflectionDllPath, reflBuffer, reflW, reflH, reflStride);
				if (SUCCEEDED(reflHr) && reflBuffer)
				{
					const int cropW = reflW < static_cast<UINT>(winW)
						? static_cast<int>(reflW) : winW;
					const int cropH = reflH < static_cast<UINT>(winH)
						? static_cast<int>(reflH) : winH;
					const RECT reflSrc{ 0, 0, cropW, cropH };
					RETURN_IF_FAILED(BlitStretchAlphaScaled(
						preview.get(), reflBuffer.get(), reflW, reflH, reflStride,
						reflSrc, winL, winT, cropW, cropH, reflectionAlphaPercent));
				}
				else
				{
					LogNativeHr(L"LoadReflectionPixels failed (continue without)", reflHr);
				}
			}

			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), tlMask, winL, winT, winR, winB, cxCapTop > 0 ? cxCapTop : cxLeft, cxLeft, false, false));
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), trMask, winL, winT, winR, winB, cxCapTop > 0 ? cxCapTop : cxRight, cxRight, true, false));
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), blMask, winL, winT, winR, winB, cxCapBot > 0 ? cxCapBot : cxLeft, cxLeft, false, true));
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), brMask, winL, winT, winR, winB, cxCapBot > 0 ? cxCapBot : cxRight, cxRight, true, true));
		}

		// ВТОРОЙ СЛОЙ: внешние тени окна (SHADOW_LEFT/RIGHT/TOP/BOTTOM) по схеме uDWM.
		if (hasAnyShadow)
		{
			RETURN_IF_FAILED(DrawWindowShadows(
				preview.get(),
				atlasBuffer.get(),
				atlasWidth,
				atlasHeight,
				atlasStride,
				margins,
				shLeftPart,
				shRightPart,
				shTopPart,
				shBotPart,
				shLeftRect,
				shRightRect,
				shTopRect,
				shBotRect,
				visL,
				visR,
				visT,
				visB,
				useL,
				useR,
				useT,
				useB,
				winL,
				winT,
				winR,
				winB));
		}

		// ТРЕТИЙ СЛОЙ: полная замкнутая рамка окна (TOPFRAME 46 + FRAMELEFT 31 + FRAMERIGHT 33 + FRAMEBOTTOM 1).
		RETURN_IF_FAILED(DrawFrameChrome(
			preview.get(),
			atlasBuffer.get(),
			atlasWidth,
			atlasHeight,
			atlasStride,
			topRect,
			leftRect,
			rightRect,
			botRect,
			topSizing,
			leftSizing,
			rightSizing,
			botSizing,
			cxCapTop,
			cxCapBot,
			cxLeft,
			cxRight,
			winL,
			winT,
			winR,
			winB,
			captionHeight,
			cyBottom));

		if (hasAnyShadow)
		{
			// Для тем вроде Windows 7 Basic, где угловой пиксель TOPFRAME прозрачен (A=0),
			// а внешние SHADOW_* присутствуют, плавно заполняем 1px просвет соседней тенью.
			RETURN_IF_FAILED(FillTransparentCornerShadowNotches(
				preview.get(), tlMask, winL, winT, winR, winB, cxCapTop > 0 ? cxCapTop : cxLeft, cxLeft, false, false));
			RETURN_IF_FAILED(FillTransparentCornerShadowNotches(
				preview.get(), trMask, winL, winT, winR, winB, cxCapTop > 0 ? cxCapTop : cxRight, cxRight, true, false));
			RETURN_IF_FAILED(FillTransparentCornerShadowNotches(
				preview.get(), blMask, winL, winT, winR, winB, cxCapBot > 0 ? cxCapBot : cxLeft, cxLeft, false, true));
			RETURN_IF_FAILED(FillTransparentCornerShadowNotches(
				preview.get(), brMask, winL, winT, winR, winB, cxCapBot > 0 ? cxCapBot : cxRight, cxRight, true, true));
		}
		else
		{
			// Если в кастомном атласе вообще нет частей SHADOW_*, очищаем запечённые тёмные уголки за скруглением.
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), tlMask, winL, winT, winR, winB, cxCapTop > 0 ? cxCapTop : cxLeft, cxLeft, false, false));
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), trMask, winL, winT, winR, winB, cxCapTop > 0 ? cxCapTop : cxRight, cxRight, true, false));
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), blMask, winL, winT, winR, winB, cxCapBot > 0 ? cxCapBot : cxLeft, cxLeft, false, true));
			RETURN_IF_FAILED(ClearRoundedCornerMask(
				preview.get(), brMask, winL, winT, winR, winB, cxCapBot > 0 ? cxCapBot : cxRight, cxRight, true, true));
		}

		// Выбор состояния кнопок на уровне всей группы:
		//  • по умолчанию state 0 (NORMAL) — как на реальном активном окне (в Win10 все фоны
		//    прозрачны, видны глифы; в Win8.1 виден только красный CLOSE + все 3 глифа);
		//  • если в state 0 пусты ВСЕ 3 фона И ВСЕ 3 глифа (как в The Red Theme, где кнопки
		//    показываются только при наведении), равномерно переключаем всю группу на первое
		//    видимое состояние (state 1 = HOT).
		std::optional<ResolvedPart> bgParts[kButtonCount]{};
		std::optional<ResolvedPart> glyphParts[kButtonCount]{};
		for (int i = 0; i < kButtonCount; ++i)
		{
			bgParts[i] = ResolveFirstPart(rects, buttonSpecs[i].bgPartIds);
			glyphParts[i] = ResolveFirstPart(rects, buttonSpecs[i].glyphPartIds);
		}

		int buttonState = 0;
		for (int st = 0; st < kButtonStateCount; ++st)
		{
			bool anyVisible = false;
			for (int i = 0; i < kButtonCount; ++i)
			{
				if (bgParts[i])
				{
					const RECT r = GetAtlasStateRect(bgParts[i]->rect, kButtonStateCount, st);
					if (HasVisibleAlpha(atlasBuffer.get(), atlasStride, atlasWidth, atlasHeight, r))
					{
						anyVisible = true;
						break;
					}
				}
				if (glyphParts[i])
				{
					const RECT r = GetAtlasStateRect(glyphParts[i]->rect, kButtonStateCount, st);
					if (HasVisibleAlpha(atlasBuffer.get(), atlasStride, atlasWidth, atlasHeight, r))
					{
						anyVisible = true;
						break;
					}
				}
			}
			if (anyVisible)
			{
				buttonState = st;
				break;
			}
		}

		// ЧЕТВЁРТЫЙ СЛОЙ: кнопки заголовка (MIN, MAX, CLOSE) вплотную без зазора справа налево
		// в реальном масштабе 1:1 Windows 10/OpenGlass (uDWM UpdateNCAreaPositionsAndSizes +
		// CMeshButton::AppendMesh):
		//  • rightInset = max(4, cxRight - 2);
		//  • btnTop = winT + 1 (сразу под 1px внешней гранью TOPFRAME), btnH = captionH - 2;
		//  • ширина каждой кнопки = 46 px (1:1 для всех превью — и 213×65 в каскаде, и 204×100 в плитках;
		//    сжимается только если 3 кнопки физически не помещаются в ширину окна);
		//  • фон кнопки рисуется 9-slice по TMT_SIZINGMARGINS (3601);
		//  • глиф центрируется в области TMT_CONTENTMARGINS (3602) без увеличения (scale ≤ 1.0)
		//    и без обрезки ContentBBox (сохраняется авторская базовая линия символов -, □, ✕).
		const int rightInset = MaxInt(4, cxRight - 2);
		const int buttonTopOffset = (captionHeight >= 16) ? 1 : 0;
		const int buttonTop = winT + buttonTopOffset;
		const int buttonHeight = MaxInt(1, captionHeight - buttonTopOffset - 1);

		const int baseButtonW = (captionHeight >= 24)
			? kDwmButtonWidth
			: MaxInt(16, static_cast<int>(std::lround(static_cast<double>(kDwmButtonWidth) * captionHeight / kDwmCaptionHeight)));
		int buttonWidths[kButtonCount] = { baseButtonW, baseButtonW, baseButtonW };
		const int maxGroupW = MaxInt(kButtonCount * 12, winW - rightInset - cxLeft - 4);
		const int rawGroupW = buttonWidths[0] + buttonWidths[1] + buttonWidths[2];
		if (rawGroupW > maxGroupW && rawGroupW > 0)
		{
			const double scale = static_cast<double>(maxGroupW) / rawGroupW;
			for (int i = 0; i < kButtonCount; ++i)
				buttonWidths[i] = MaxInt(12, static_cast<int>(std::lround(buttonWidths[i] * scale)));
		}

		int buttonXs[kButtonCount]{};
		int xCursor = winR - rightInset;
		for (int i = kButtonCount - 1; i >= 0; --i)
		{
			xCursor -= buttonWidths[i];
			buttonXs[i] = xCursor;
		}

		{
			WCHAR sizeLog[256]{};
			swprintf_s(
				sizeLog,
				L"Composite canvas=%dx%d win=[%d,%d,%d,%d] caption=%d bot=%d borders=%d/%d shadows=%d/%d/%d/%d state=%d btns=%d/%d/%d",
				outWidth, outHeight, winL, winT, winR, winB,
				captionHeight, cyBottom, cxLeft, cxRight,
				useL, useR, useT, useB, buttonState,
				buttonWidths[0], buttonWidths[1], buttonWidths[2]);
			LogNative(sizeLog);
		}

		for (int i = 0; i < kButtonCount; ++i)
		{
			const int bx = buttonXs[i];
			const int bw = buttonWidths[i];

			ThemeMargins bgSizing{};
			ThemeMargins bgContent{};
			if (bgParts[i])
			{
				bgSizing = GetMarginsOrZero(margins, bgParts[i]->partId, STATE_NORMAL, TMT_SIZINGMARGINS);
				bgContent = GetMarginsOrZero(margins, bgParts[i]->partId, STATE_NORMAL, TMT_CONTENTMARGINS);

				const RECT bgRect = GetAtlasStateRect(bgParts[i]->rect, kButtonStateCount, buttonState);
				if (RectWidth(bgRect) > 0 && RectHeight(bgRect) > 0)
				{
					RETURN_IF_FAILED(BlitNineGrid(
						preview.get(),
						atlasBuffer.get(),
						atlasWidth,
						atlasHeight,
						atlasStride,
						bgRect,
						bgSizing,
						bx,
						buttonTop,
						bw,
						buttonHeight));
				}
			}

			if (glyphParts[i])
			{
				const RECT glyphRect = GetAtlasStateRect(glyphParts[i]->rect, kButtonStateCount, buttonState);
				const int gw = RectWidth(glyphRect);
				const int gh = RectHeight(glyphRect);
				if (gw > 0 && gh > 0)
				{
					int cl = bgContent.cxLeftWidth;
					int cr = bgContent.cxRightWidth;
					int ct = bgContent.cyTopHeight;
					int cb = bgContent.cyBottomHeight;

					double availW = static_cast<double>(bw - (cl + cr));
					double availH = static_cast<double>(buttonHeight - (ct + cb));
					if (availW <= 0.0 || availH <= 0.0)
					{
						cl = cr = ct = cb = 0;
						availW = static_cast<double>(bw);
						availH = static_cast<double>(buttonHeight);
					}

					const double scale = MinDouble(1.0, MinDouble(availW / gw, availH / gh));
					const int drawW = MaxInt(1, static_cast<int>(std::lround(gw * scale)));
					const int drawH = MaxInt(1, static_cast<int>(std::lround(gh * scale)));
					const int drawX = bx + cl + static_cast<int>(std::floor((availW - drawW) * 0.5 + 0.5));
					const int drawY = buttonTop + ct + static_cast<int>(std::floor((availH - drawH) * 0.5 + 0.5));

					RETURN_IF_FAILED(BlitStretch(
						preview.get(),
						atlasBuffer.get(),
						atlasWidth,
						atlasHeight,
						atlasStride,
						glyphRect,
						drawX,
						drawY,
						drawW,
						drawH));
				}
			}
		}

		if (outShadowInsets)
		{
			outShadowInsets->cxLeftWidth = useL;
			outShadowInsets->cxRightWidth = useR;
			outShadowInsets->cyTopHeight = useT;
			outShadowInsets->cyBottomHeight = useB;
		}

		*outPreview = preview.detach();
		return S_OK;
	}

	HRESULT SaveBitmapToPNG(
		IWICImagingFactory* wicFactory,
		IWICBitmap* bitmap,
		LPCWSTR outputPath) noexcept
	{
		if (!wicFactory || !bitmap || !outputPath)
			return E_POINTER;

		wil::com_ptr<IWICBitmapEncoder> encoder;
		RETURN_IF_FAILED(wicFactory->CreateEncoder(GUID_ContainerFormatPng, nullptr, encoder.put()));

		wil::com_ptr<IWICStream> stream;
		RETURN_IF_FAILED(wicFactory->CreateStream(stream.put()));
		RETURN_IF_FAILED(stream->InitializeFromFilename(outputPath, GENERIC_WRITE));

		RETURN_IF_FAILED(encoder->Initialize(stream.get(), WICBitmapEncoderNoCache));

		wil::com_ptr<IWICBitmapFrameEncode> frame;
		RETURN_IF_FAILED(encoder->CreateNewFrame(frame.put(), nullptr));
		RETURN_IF_FAILED(frame->Initialize(nullptr));

		UINT width{}, height{};
		RETURN_IF_FAILED(bitmap->GetSize(&width, &height));
		RETURN_IF_FAILED(frame->SetSize(width, height));

		WICPixelFormatGUID format = GUID_WICPixelFormat32bppPBGRA;
		RETURN_IF_FAILED(frame->SetPixelFormat(&format));

		RETURN_IF_FAILED(frame->WriteSource(bitmap, nullptr));

		RETURN_IF_FAILED(frame->Commit());
		RETURN_IF_FAILED(encoder->Commit());

		return S_OK;
	}
}

namespace
{
	HRESULT GenerateAtlasPreviewImpl(
		LPCWSTR atlasPath,
		LPCWSTR layoutPath,
		LPCWSTR outputPath,
		UINT targetWidth,
		UINT targetHeight,
		LPCWSTR reflectionDllPath,
		UINT reflectionAlphaPercent,
		bool shadowsOutsideTarget,
		INT* outShadowLeft,
		INT* outShadowTop,
		INT* outShadowRight,
		INT* outShadowBottom) noexcept
	{
		try
		{
			using namespace GlassSettingsNative::AtlasPreview;

			if (!atlasPath || !layoutPath || !outputPath)
				return E_POINTER;

			if (targetWidth == 0 || targetHeight == 0)
				return E_INVALIDARG;

			{
				WCHAR entry[768]{};
				swprintf_s(
					entry,
					L"GenerateAtlasPreview start atlas=%s layout=%s output=%s size=%ux%u overflow=%d",
					atlasPath,
					layoutPath,
					outputPath,
					targetWidth,
					targetHeight,
					shadowsOutsideTarget ? 1 : 0);
				LogNative(entry);
			}

			const auto coInit = EnsureComInitialized();

			wil::com_ptr<IWICImagingFactory> wicFactory;
			HRESULT hr = CoCreateInstance(
				CLSID_WICImagingFactory,
				nullptr,
				CLSCTX_INPROC_SERVER,
				IID_PPV_ARGS(wicFactory.put())
			);
			if (FAILED(hr))
			{
				LogNativeHr(L"CoCreateInstance(WIC)", hr);
				return hr;
			}

			RectMap rects;
			MarginsMap margins;
			hr = ParseLayoutFile(layoutPath, rects, margins);
			if (FAILED(hr))
			{
				LogNativeHr(L"ParseLayoutFile", hr);
				return hr;
			}

			wil::com_ptr<IWICBitmapSource> atlasBitmap;
			hr = LoadAtlasBitmap(wicFactory.get(), atlasPath, atlasBitmap.put(), nullptr, nullptr);
			if (FAILED(hr))
			{
				LogNativeHr(L"LoadAtlasBitmap", hr);
				return hr;
			}

			ThemeMargins shadowInsets{};
			wil::com_ptr<IWICBitmap> preview;
			hr = CompositePreview(
				wicFactory.get(),
				atlasBitmap.get(),
				rects,
				margins,
				targetWidth,
				targetHeight,
				reflectionDllPath,
				reflectionAlphaPercent,
				preview.put(),
				shadowsOutsideTarget,
				&shadowInsets);
			if (FAILED(hr))
			{
				LogNativeHr(L"CompositePreview", hr);
				return hr;
			}

			hr = SaveBitmapToPNG(wicFactory.get(), preview.get(), outputPath);
			if (FAILED(hr))
			{
				LogNativeHr(L"SaveBitmapToPNG", hr);
				return hr;
			}

			if (outShadowLeft)
				*outShadowLeft = shadowInsets.cxLeftWidth;
			if (outShadowTop)
				*outShadowTop = shadowInsets.cyTopHeight;
			if (outShadowRight)
				*outShadowRight = shadowInsets.cxRightWidth;
			if (outShadowBottom)
				*outShadowBottom = shadowInsets.cyBottomHeight;

			LogNative(L"GenerateAtlasPreview success");
			return S_OK;
		}
		catch (...)
		{
			GlassSettingsNative::AtlasPreview::LogNative(L"GenerateAtlasPreview exception");
			return E_FAIL;
		}
	}

	HRESULT GenerateCurrentThemeAtlasPreviewImpl(
		LPCWSTR outputPath,
		UINT targetWidth,
		UINT targetHeight,
		LPCWSTR reflectionDllPath,
		UINT reflectionAlphaPercent,
		bool shadowsOutsideTarget,
		INT* outShadowLeft,
		INT* outShadowTop,
		INT* outShadowRight,
		INT* outShadowBottom) noexcept
	{
		try
		{
			using namespace GlassSettingsNative::AtlasPreview;

			if (!outputPath)
				return E_POINTER;
			if (targetWidth == 0 || targetHeight == 0)
				return E_INVALIDARG;

			const auto coInit = EnsureComInitialized();

			wil::com_ptr<IWICImagingFactory> wicFactory;
			HRESULT hr = CoCreateInstance(
				CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
				IID_PPV_ARGS(wicFactory.put()));
			if (FAILED(hr))
			{
				LogNativeHr(L"CoCreateInstance(WIC)", hr);
				return hr;
			}

			WCHAR themeFileName[MAX_PATH]{};
			hr = GetCurrentThemeName(themeFileName, ARRAYSIZE(themeFileName), nullptr, 0, nullptr, 0);
			if (FAILED(hr))
			{
				LogNativeHr(L"GetCurrentThemeName", hr);
				return hr;
			}

			// Флаги ровно как в OpenGlass (CustomThemeAtlasLoader): GetThemeStream читает
			// DISKSTREAM именно из data-file модуля .msstyles. AS_IMAGE_RESOURCE здесь даёт
			// ERROR_NOT_FOUND.
			const HMODULE themeModule = LoadLibraryExW(
				themeFileName, nullptr,
				LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_SEARCH_SYSTEM32);
			if (!themeModule)
			{
				hr = HRESULT_FROM_WIN32(GetLastError());
				LogNativeHr(L"LoadLibraryEx(msstyles)", hr);
				return hr;
			}
			const auto freeThemeModule = wil::scope_exit([themeModule] { FreeLibrary(themeModule); });

			const HTHEME hTheme = OpenThemeData(nullptr, L"DWMWindow");
			if (!hTheme)
			{
				LogNative(L"OpenThemeData(DWMWindow) returned null");
				return E_FAIL;
			}
			const auto closeTheme = wil::scope_exit([hTheme] { CloseThemeData(hTheme); });

			// part = DWM_WINDOW_THEME_PART::COMMON (0), prop = TMT_DISKSTREAM — общий атлас темы.
			void* streamAddr = nullptr;
			DWORD streamSize = 0;
			hr = GetThemeStream(hTheme, 0, 0, TMT_DISKSTREAM, &streamAddr, &streamSize, themeModule);
			if (FAILED(hr) || !streamAddr || streamSize == 0)
			{
				LogNativeHr(L"GetThemeStream(TMT_DISKSTREAM)", FAILED(hr) ? hr : E_FAIL);
				return FAILED(hr) ? hr : E_FAIL;
			}

			wil::com_ptr<IWICBitmap> atlasBitmap;
			hr = DecodeImageBytes(wicFactory.get(), static_cast<const BYTE*>(streamAddr), streamSize, atlasBitmap.put());
			if (FAILED(hr))
			{
				LogNativeHr(L"DecodeImageBytes(atlas)", hr);
				return hr;
			}

			RectMap rects;
			MarginsMap margins;
			for (int part = 1; part <= 91; ++part)
			{
				RECT rc{};
				if (SUCCEEDED(GetThemeRect(hTheme, part, STATE_NORMAL, TMT_ATLASRECT, &rc)))
					rects[MakeLayoutKey(part, STATE_NORMAL, TMT_ATLASRECT)] = rc;

				MARGINS mg{};
				if (SUCCEEDED(GetThemeMargins(hTheme, nullptr, part, STATE_NORMAL, TMT_SIZINGMARGINS, nullptr, &mg)))
				{
					margins[MakeLayoutKey(part, STATE_NORMAL, TMT_SIZINGMARGINS)] =
						ThemeMargins{ mg.cxLeftWidth, mg.cxRightWidth, mg.cyTopHeight, mg.cyBottomHeight };
				}
				if (SUCCEEDED(GetThemeMargins(hTheme, nullptr, part, STATE_NORMAL, TMT_CONTENTMARGINS, nullptr, &mg)))
				{
					margins[MakeLayoutKey(part, STATE_NORMAL, TMT_CONTENTMARGINS)] =
						ThemeMargins{ mg.cxLeftWidth, mg.cxRightWidth, mg.cyTopHeight, mg.cyBottomHeight };
				}
			}

			if (rects.empty())
			{
				LogNative(L"GenerateCurrentThemeAtlasPreview: no atlas rects");
				return E_FAIL;
			}

			ThemeMargins shadowInsets{};
			wil::com_ptr<IWICBitmap> preview;
			hr = CompositePreview(
				wicFactory.get(),
				atlasBitmap.get(),
				rects,
				margins,
				targetWidth,
				targetHeight,
				reflectionDllPath,
				reflectionAlphaPercent,
				preview.put(),
				shadowsOutsideTarget,
				&shadowInsets);
			if (FAILED(hr))
			{
				LogNativeHr(L"CompositePreview(currentTheme)", hr);
				return hr;
			}

			hr = SaveBitmapToPNG(wicFactory.get(), preview.get(), outputPath);
			if (FAILED(hr))
			{
				LogNativeHr(L"SaveBitmapToPNG(currentTheme)", hr);
				return hr;
			}

			if (outShadowLeft)
				*outShadowLeft = shadowInsets.cxLeftWidth;
			if (outShadowTop)
				*outShadowTop = shadowInsets.cyTopHeight;
			if (outShadowRight)
				*outShadowRight = shadowInsets.cxRightWidth;
			if (outShadowBottom)
				*outShadowBottom = shadowInsets.cyBottomHeight;

			LogNative(L"GenerateCurrentThemeAtlasPreview success");
			return S_OK;
		}
		catch (...)
		{
			GlassSettingsNative::AtlasPreview::LogNative(L"GenerateCurrentThemeAtlasPreview exception");
			return E_FAIL;
		}
	}
}

extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_GenerateAtlasPreview(
	LPCWSTR atlasPath,
	LPCWSTR layoutPath,
	LPCWSTR outputPath,
	UINT targetWidth,
	UINT targetHeight,
	LPCWSTR reflectionDllPath,
	UINT reflectionAlphaPercent)
{
	return GenerateAtlasPreviewImpl(
		atlasPath,
		layoutPath,
		outputPath,
		targetWidth,
		targetHeight,
		reflectionDllPath,
		reflectionAlphaPercent,
		false,
		nullptr,
		nullptr,
		nullptr,
		nullptr);
}

// Превью атласа с фиксированным размером самого прямоугольника окна (windowWidth×windowHeight):
// реальные тени SHADOW_* выходят наружу за пределы окна, а их фактические отступы возвращаются
// через outShadowLeft/Top/Right/Bottom для позиционирования Image в каскаде без обрезки теней.
extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_GenerateAtlasPreviewWindow(
	LPCWSTR atlasPath,
	LPCWSTR layoutPath,
	LPCWSTR outputPath,
	UINT windowWidth,
	UINT windowHeight,
	LPCWSTR reflectionDllPath,
	UINT reflectionAlphaPercent,
	INT* outShadowLeft,
	INT* outShadowTop,
	INT* outShadowRight,
	INT* outShadowBottom)
{
	return GenerateAtlasPreviewImpl(
		atlasPath,
		layoutPath,
		outputPath,
		windowWidth,
		windowHeight,
		reflectionDllPath,
		reflectionAlphaPercent,
		true,
		outShadowLeft,
		outShadowTop,
		outShadowRight,
		outShadowBottom);
}

// Извлечение изображения-ресурса из DLL в PNG-файл.
// Дефолт отражения: dllPath=OpenGlass.dll, resId=102, resType="PNG".
// Дефолт материала: dllPath=Windows.UI.Xaml.Controls.dll, resId=2000, resType="#10" (RT_RCDATA).
extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_ExtractResourceImage(
	LPCWSTR dllPath,
	UINT resId,
	LPCWSTR resType,
	LPCWSTR outputPath)
{
	try
	{
		using namespace GlassSettingsNative::AtlasPreview;

		if (!dllPath || !resType || !outputPath)
			return E_POINTER;

		const auto coInit = EnsureComInitialized();

		wil::com_ptr<IWICImagingFactory> wicFactory;
		HRESULT hr = CoCreateInstance(
			CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER,
			IID_PPV_ARGS(wicFactory.put()));
		if (FAILED(hr))
		{
			LogNativeHr(L"CoCreateInstance(WIC)", hr);
			return hr;
		}

		wil::com_ptr<IWICBitmap> bitmap;
		hr = DecodeResourceToBitmap(wicFactory.get(), dllPath, resId, resType, bitmap.put());
		if (FAILED(hr))
		{
			LogNativeHr(L"DecodeResourceToBitmap", hr);
			return hr;
		}

		hr = SaveBitmapToPNG(wicFactory.get(), bitmap.get(), outputPath);
		if (FAILED(hr))
		{
			LogNativeHr(L"SaveBitmapToPNG(resource)", hr);
			return hr;
		}

		LogNative(L"ExtractResourceImage success");
		return S_OK;
	}
	catch (...)
	{
		GlassSettingsNative::AtlasPreview::LogNative(L"ExtractResourceImage exception");
		return E_FAIL;
	}
}

// Превью окна для текущего визуального стиля: атлас и раскладка берутся
// напрямую из активной .msstyles через theme API (без .layout/.png на диске).
// Повтор логики экспорта атласа из OpenGlassGUI + CustomThemeAtlasLoader.
extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_GenerateCurrentThemeAtlasPreview(
	LPCWSTR outputPath,
	UINT targetWidth,
	UINT targetHeight,
	LPCWSTR reflectionDllPath,
	UINT reflectionAlphaPercent)
{
	return GenerateCurrentThemeAtlasPreviewImpl(
		outputPath,
		targetWidth,
		targetHeight,
		reflectionDllPath,
		reflectionAlphaPercent,
		false,
		nullptr,
		nullptr,
		nullptr,
		nullptr);
}

extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_GenerateCurrentThemeAtlasPreviewWindow(
	LPCWSTR outputPath,
	UINT windowWidth,
	UINT windowHeight,
	LPCWSTR reflectionDllPath,
	UINT reflectionAlphaPercent,
	INT* outShadowLeft,
	INT* outShadowTop,
	INT* outShadowRight,
	INT* outShadowBottom)
{
	return GenerateCurrentThemeAtlasPreviewImpl(
		outputPath,
		windowWidth,
		windowHeight,
		reflectionDllPath,
		reflectionAlphaPercent,
		true,
		outShadowLeft,
		outShadowTop,
		outShadowRight,
		outShadowBottom);
}

// Экспорт «сырого» атласа активной темы: DISKSTREAM (PNG) пишется как есть в
// outputPngPath, рядом создаётся сопутствующий «<outputPngPath>.layout» с ATLASRECT
// и SIZINGMARGINS/CONTENTMARGINS — формат, совместимый с ParseLayoutFile и
// CustomThemeAtlas из OpenGlass (донор: OpenGlassGUI «Export current theme atlas»).
extern "C" __declspec(dllexport) HRESULT WINAPI GlassSettings_ExportCurrentThemeAtlas(
	LPCWSTR outputPngPath)
{
	try
	{
		using namespace GlassSettingsNative::AtlasPreview;

		if (!outputPngPath || !*outputPngPath)
			return E_POINTER;

		WCHAR themeFileName[MAX_PATH]{};
		HRESULT hr = GetCurrentThemeName(themeFileName, ARRAYSIZE(themeFileName), nullptr, 0, nullptr, 0);
		if (FAILED(hr))
		{
			LogNativeHr(L"GetCurrentThemeName", hr);
			return hr;
		}

		const HMODULE themeModule = LoadLibraryExW(
			themeFileName, nullptr,
			LOAD_LIBRARY_AS_DATAFILE | LOAD_LIBRARY_SEARCH_SYSTEM32);
		if (!themeModule)
		{
			hr = HRESULT_FROM_WIN32(GetLastError());
			LogNativeHr(L"LoadLibraryEx(msstyles)", hr);
			return hr;
		}
		const auto freeThemeModule = wil::scope_exit([themeModule] { FreeLibrary(themeModule); });

		const HTHEME hTheme = OpenThemeData(nullptr, L"DWMWindow");
		if (!hTheme)
		{
			LogNative(L"OpenThemeData(DWMWindow) returned null");
			return E_FAIL;
		}
		const auto closeTheme = wil::scope_exit([hTheme] { CloseThemeData(hTheme); });

		void* streamAddr = nullptr;
		DWORD streamSize = 0;
		hr = GetThemeStream(hTheme, 0, 0, TMT_DISKSTREAM, &streamAddr, &streamSize, themeModule);
		if (FAILED(hr) || !streamAddr || streamSize == 0)
		{
			LogNativeHr(L"GetThemeStream(TMT_DISKSTREAM)", FAILED(hr) ? hr : E_FAIL);
			return FAILED(hr) ? hr : E_FAIL;
		}

		// Сам атлас (PNG) — побайтно как в .msstyles.
		{
			wil::unique_hfile file{ CreateFileW(
				outputPngPath, GENERIC_WRITE, 0, nullptr,
				CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr) };
			if (!file)
			{
				hr = HRESULT_FROM_WIN32(GetLastError());
				LogNativeHr(L"CreateFile(atlas png)", hr);
				return hr;
			}

			DWORD written = 0;
			if (!WriteFile(file.get(), streamAddr, streamSize, &written, nullptr) || written != streamSize)
			{
				hr = HRESULT_FROM_WIN32(GetLastError());
				LogNativeHr(L"WriteFile(atlas png)", hr);
				return hr;
			}
		}

		// Сопутствующий .layout (best-effort): прямоугольники и поля частей DWMWindow.
		std::wstring layoutPath{ outputPngPath };
		layoutPath += L".layout";
		{
			wil::unique_hfile layoutFile{ CreateFileW(
				layoutPath.c_str(), GENERIC_WRITE, 0, nullptr,
				CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr) };
			if (layoutFile)
			{
				std::string content;
				char buffer[256];

				content += "# Rects\n# 8002 = TMT_ATLASRECT\n";
				for (int part = 1; part < 100; ++part)
				{
					RECT rc{};
					if (SUCCEEDED(GetThemeRect(hTheme, part, 0, TMT_ATLASRECT, &rc)))
					{
						const int len = sprintf_s(buffer, "%u;0;8002=%ld,%ld,%ld,%ld\n",
							part, rc.left, rc.top, rc.right, rc.bottom);
						if (len > 0)
							content.append(buffer, len);
					}
				}

				content += "\n# Margins\n# 3601 = TMT_SIZINGMARGINS\n# 3602 = TMT_CONTENTMARGINS\n";
				for (int part = 1; part < 100; ++part)
				{
					MARGINS mg{};
					if (SUCCEEDED(GetThemeMargins(hTheme, nullptr, part, 0, TMT_SIZINGMARGINS, nullptr, &mg)))
					{
						const int len = sprintf_s(buffer, "%u;0;3601=%d,%d,%d,%d\n",
							part, mg.cxLeftWidth, mg.cxRightWidth, mg.cyTopHeight, mg.cyBottomHeight);
						if (len > 0)
							content.append(buffer, len);
					}
					if (SUCCEEDED(GetThemeMargins(hTheme, nullptr, part, 0, TMT_CONTENTMARGINS, nullptr, &mg)))
					{
						const int len = sprintf_s(buffer, "%u;0;3602=%d,%d,%d,%d\n",
							part, mg.cxLeftWidth, mg.cxRightWidth, mg.cyTopHeight, mg.cyBottomHeight);
						if (len > 0)
							content.append(buffer, len);
					}
				}

				if (!content.empty())
				{
					DWORD written = 0;
					WriteFile(layoutFile.get(), content.c_str(),
						static_cast<DWORD>(content.size()), &written, nullptr);
				}
			}
		}

		LogNative(L"ExportCurrentThemeAtlas success");
		return S_OK;
	}
	catch (...)
	{
		GlassSettingsNative::AtlasPreview::LogNative(L"ExportCurrentThemeAtlas exception");
		return E_FAIL;
	}
}
