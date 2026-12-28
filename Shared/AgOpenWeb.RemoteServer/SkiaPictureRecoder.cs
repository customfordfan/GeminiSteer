// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Services.Interfaces;
using SkiaSharp;

namespace AgOpenWeb.RemoteServer;

/// <summary>
/// A user's picture decoded by SkiaSharp and written again as a new PNG, its pixels only (fork only: the machine
/// pictures, <c>MachinePictureService</c>). Holds no state: any thread may call it.
/// </summary>
public sealed class SkiaPictureRecoder : IPictureRecoder
{
    public byte[]? RecodePng(byte[] png, int maxSide, out int width, out int height, out string? refusal)
    {
        width = height = 0;
        refusal = null;
        try
        {
            using var data = SKData.CreateCopy(png);
            using var codec = SKCodec.Create(data);
            if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png)
            {
                refusal = "picture.png is not a PNG picture the app reads.";
                return null;
            }
            var size = codec.Info;
            if (size.Width <= 0 || size.Height <= 0 || size.Width > maxSide || size.Height > maxSide)
            {
                refusal = $"picture.png is {size.Width} by {size.Height} pixels; it may have at most {maxSide} each way.";
                return null;
            }
            var info = new SKImageInfo(size.Width, size.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
            using var bitmap = new SKBitmap(info);
            var result = codec.GetPixels(info, bitmap.GetPixels());
            if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            {
                refusal = "picture.png could not be read: " + result + ".";
                return null;
            }
            if (result == SKCodecResult.IncompleteInput)
            {
                refusal = "picture.png is cut short (damaged).";
                return null;
            }
            using var image = SKImage.FromBitmap(bitmap);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 100);
            if (encoded is null)
            {
                refusal = "picture.png could not be written again.";
                return null;
            }
            width = size.Width;
            height = size.Height;
            return encoded.ToArray();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OutOfMemoryException)
        {
            refusal = "picture.png could not be read.";
            return null;
        }
    }
}
