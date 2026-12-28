// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

namespace AgOpenWeb.Services.Interfaces;

/// <summary>
/// Decodes a picture a user gave and writes its pixels again as a new PNG, so nothing of the file but its pixels is
/// kept (no text chunks, no other data hidden in it). Made by the web host, which has SkiaSharp
/// (<c>SkiaPictureRecoder</c>); any thread may call it.
/// </summary>
public interface IPictureRecoder
{
    /// <summary>
    /// The picture's pixels written again as a PNG, or null with the reason (in words for the operator) when the bytes
    /// are not a PNG it can read or the picture is wider or taller than <paramref name="maxSide"/> pixels. The size is
    /// checked from the file's header before anything is decoded.
    /// </summary>
    byte[]? RecodePng(byte[] png, int maxSide, out int width, out int height, out string? refusal);
}
