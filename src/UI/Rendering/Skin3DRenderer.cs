using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AetherMC.Services;

namespace AetherMC.UI.Rendering;

/// <summary>
/// Pure-C# software 3D voxel Minecraft character & isometric head engine.
/// Features full Z-buffered perspective 3D rendering of all 6 body parts + 64x64 2nd-layer overlays,
/// studio key/fill lighting, crisp nearest-neighbor pixel art, and sub-millisecond frame times for silky 360° drag rotation.
/// </summary>
public static class Skin3DRenderer
{
    public readonly record struct SkinData(byte[] Pixels, int Width, int Height);

    private readonly record struct Vec3(double X, double Y, double Z);
    private readonly record struct ProjVert(double Sx, double Sy, double InvZ, double U, double V);

    public static SkinData LoadOrDefault(byte[]? pngBytes, bool slimAlex)
    {
        if (pngBytes != null)
        {
            var decoded = DecodeSkin(pngBytes);
            if (decoded.HasValue) return decoded.Value;
        }
        return BuildProceduralSkin(slimAlex);
    }

    public static BitmapSource RenderIsometricHead(byte[]? pngBytes, bool slimAlex, int size = 96)
    {
        var skin = LoadOrDefault(pngBytes, slimAlex);
        var buf = new byte[size * size * 4];
        var zbuf = new float[size * size];
        Array.Fill(zbuf, float.NegativeInfinity);

        DrawSoftShadowEllipse(buf, size, size, size * 0.50, size * 0.89, size * 0.30, size * 0.075, 58);

        double yaw = -26.0 * Math.PI / 180.0;
        double pitch = 14.0 * Math.PI / 180.0;
        double camZ = 42.0;
        double focal = size * 2.55;
        double cx = size * 0.50;
        double cy = size * 0.49;

        // Inner head centered at origin
        DrawVoxelBox(buf, zbuf, size, size, skin,
            -4, -4, -4, 8, 8, 8,
            u0: 0, v0: 0, texW: 8, texH: 8, texD: 8,
            yaw, pitch, camZ, focal, cx, cy, isOverlay: false);

        // Outer 3D hat overlay (inflated slightly)
        DrawVoxelBox(buf, zbuf, size, size, skin,
            -4.36, -4.36, -4.36, 8.72, 8.72, 8.72,
            u0: 32, v0: 0, texW: 8, texH: 8, texD: 8,
            yaw, pitch, camZ, focal, cx, cy, isOverlay: true);

        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, buf, size * 4);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// Renders a full-body 3D Minecraft character at arbitrary yaw/pitch angles into a WriteableBitmap or frozen BitmapSource.
    /// </summary>
    public static void RenderFullBody3DIntoBuffer(
        SkinData skin, bool slimAlex,
        double yawDeg, double pitchDeg, double limbSwingRad,
        byte[] bgraBuffer, float[] zBuffer, int width, int height,
        double strideAmplitude = 1.0)
    {
        Array.Clear(bgraBuffer, 0, bgraBuffer.Length);
        Array.Fill(zBuffer, float.NegativeInfinity);

        // Soft studio floor shadow directly beneath feet
        DrawSoftShadowEllipse(bgraBuffer, width, height, width * 0.50, height * 0.905, width * 0.27, height * 0.042, 76);

        double yaw = yawDeg * Math.PI / 180.0;
        double pitch = pitchDeg * Math.PI / 180.0;
        double camZ = 78.0;
        double focal = Math.Min(width * 2.65, height * 2.02);
        double cx = width * 0.50;
        double cy = height * 0.505;

        int armW = slimAlex ? 3 : 4;
        bool modern64 = skin.Height >= 64;

        // Subtle natural heroic stance swing (amplifies smoothly into an eager walk stride when hovering Launch!)
        double armSwing = Math.Sin(limbSwingRad) * 0.13 * strideAmplitude;
        double legSwing = Math.Sin(limbSwingRad) * 0.08 * strideAmplitude;

        // --- PASS 1: OPAQUE INNER BODY PARTS ---
        // Head (y: -16 .. -8)
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            -4, -16, -4, 8, 8, 8,
            0, 0, 8, 8, 8, yaw, pitch, camZ, focal, cx, cy, isOverlay: false);

        // Torso (y: -8 .. +4)
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            -4, -8, -2, 8, 12, 4,
            16, 16, 8, 12, 4, yaw, pitch, camZ, focal, cx, cy, isOverlay: false);

        // Right Arm (-X side, shoulder pivot at y=-6)
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            -4 - armW, -8, -2, armW, 12, 4,
            40, 16, armW, 12, 4, yaw, pitch, camZ, focal, cx, cy,
            isOverlay: false, pivotY: -6, localRotX: armSwing, localRotZ: 0.04);

        // Left Arm (+X side)
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            4, -8, -2, armW, 12, 4,
            modern64 ? 32 : 40, modern64 ? 48 : 16, armW, 12, 4, yaw, pitch, camZ, focal, cx, cy,
            isOverlay: false, pivotY: -6, localRotX: -armSwing, localRotZ: -0.04);

        // Right Leg (-X side, hip pivot at y=+4)
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            -4, 4, -2, 4, 12, 4,
            0, 16, 4, 12, 4, yaw, pitch, camZ, focal, cx, cy,
            isOverlay: false, pivotY: 4, localRotX: -legSwing);

        // Left Leg (+X side)
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            0, 4, -2, 4, 12, 4,
            modern64 ? 16 : 0, modern64 ? 48 : 16, 4, 12, 4, yaw, pitch, camZ, focal, cx, cy,
            isOverlay: false, pivotY: 4, localRotX: legSwing);

        // --- PASS 2: 3D SECOND-LAYER OVERLAYS (Hat, Jacket, Sleeves, Pants) ---
        DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
            -4.42, -16.42, -4.42, 8.84, 8.84, 8.84,
            32, 0, 8, 8, 8, yaw, pitch, camZ, focal, cx, cy, isOverlay: true);

        if (modern64)
        {
            const double pad = 0.28;
            // Jacket
            DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
                -4 - pad, -8 - pad, -2 - pad, 8 + pad * 2, 12 + pad * 2, 4 + pad * 2,
                16, 32, 8, 12, 4, yaw, pitch, camZ, focal, cx, cy, isOverlay: true);

            // Right Sleeve
            DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
                -4 - armW - pad, -8 - pad, -2 - pad, armW + pad * 2, 12 + pad * 2, 4 + pad * 2,
                40, 32, armW, 12, 4, yaw, pitch, camZ, focal, cx, cy,
                isOverlay: true, pivotY: -6, localRotX: armSwing, localRotZ: 0.04);

            // Left Sleeve
            DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
                4 - pad, -8 - pad, -2 - pad, armW + pad * 2, 12 + pad * 2, 4 + pad * 2,
                48, 48, armW, 12, 4, yaw, pitch, camZ, focal, cx, cy,
                isOverlay: true, pivotY: -6, localRotX: -armSwing, localRotZ: -0.04);

            // Right Pants
            DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
                -4 - pad, 4 - pad, -2 - pad, 4 + pad * 2, 12 + pad * 2, 4 + pad * 2,
                0, 32, 4, 12, 4, yaw, pitch, camZ, focal, cx, cy,
                isOverlay: true, pivotY: 4, localRotX: -legSwing);

            // Left Pants
            DrawVoxelBox(bgraBuffer, zBuffer, width, height, skin,
                0 - pad, 4 - pad, -2 - pad, 4 + pad * 2, 12 + pad * 2, 4 + pad * 2,
                0, 48, 4, 12, 4, yaw, pitch, camZ, focal, cx, cy,
                isOverlay: true, pivotY: 4, localRotX: legSwing);
        }
    }

    public static BitmapSource RenderFullBodyPreview(byte[]? pngBytes, bool slimAlex, int pixelScale = 7, double yawDeg = -22, double pitchDeg = 7)
    {
        var skin = LoadOrDefault(pngBytes, slimAlex);
        int w = 18 * pixelScale;
        int h = 36 * pixelScale;
        var buf = new byte[w * h * 4];
        var zbuf = new float[w * h];
        RenderFullBody3DIntoBuffer(skin, slimAlex, yawDeg, pitchDeg, 0.35, buf, zbuf, w, h);
        var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, buf, w * 4);
        bmp.Freeze();
        return bmp;
    }

    public static async Task<(string? SkinUrl, bool Slim)> TryFetchMojangSkinByUsernameAsync(string username, CancellationToken ct = default)
    {
        try
        {
            var profJson = await HttpClientFactory.GetStringWithFallbackAsync(
                [$"https://api.mojang.com/users/profiles/minecraft/{Uri.EscapeDataString(username.Trim())}"], ct, perUrlTimeoutSec: 8);
            using var pDoc = JsonDocument.Parse(profJson);
            var uuid = pDoc.RootElement.GetProperty("id").GetString();
            if (string.IsNullOrWhiteSpace(uuid)) return (null, false);

            var sessJson = await HttpClientFactory.GetStringWithFallbackAsync(
                [$"https://sessionserver.mojang.com/session/minecraft/profile/{uuid}"], ct, perUrlTimeoutSec: 8);
            using var sDoc = JsonDocument.Parse(sessJson);
            if (sDoc.RootElement.TryGetProperty("properties", out var props))
            {
                foreach (var prop in props.EnumerateArray())
                {
                    if (prop.GetProperty("name").GetString() == "textures")
                    {
                        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(prop.GetProperty("value").GetString()!));
                        using var tDoc = JsonDocument.Parse(decoded);
                        if (tDoc.RootElement.TryGetProperty("textures", out var tex) &&
                            tex.TryGetProperty("SKIN", out var skin))
                        {
                            var url = skin.GetProperty("url").GetString();
                            bool slim = skin.TryGetProperty("metadata", out var meta) &&
                                        meta.TryGetProperty("model", out var mdl) &&
                                        string.Equals(mdl.GetString(), "slim", StringComparison.OrdinalIgnoreCase);
                            return (url, slim);
                        }
                    }
                }
            }
        }
        catch { }
        return (null, false);
    }

    #region 3D Box Transform & Z-Buffered Rasterizer

    private static void DrawVoxelBox(
        byte[] dst, float[] zbuf, int w, int h, SkinData skin,
        double x0, double y0, double z0, double bw, double bh, double bd,
        int u0, int v0, int texW, int texH, int texD,
        double yaw, double pitch, double camZ, double focal, double cx, double cy,
        bool isOverlay, double pivotY = 0, double localRotX = 0, double localRotZ = 0)
    {
        double x1 = x0 + bw;
        double y1 = y0 + bh;
        double z1 = z0 + bd;
        double pivotX = (x0 + x1) * 0.5;
        double pivotZ = (z0 + z1) * 0.5;

        // 8 corners of the box
        var raw = new Vec3[8]
        {
            new(x0, y0, z0), // 0: L-T-Back
            new(x1, y0, z0), // 1: R-T-Back
            new(x1, y1, z0), // 2: R-B-Back
            new(x0, y1, z0), // 3: L-B-Back
            new(x0, y0, z1), // 4: L-T-Front
            new(x1, y0, z1), // 5: R-T-Front
            new(x1, y1, z1), // 6: R-B-Front
            new(x0, y1, z1), // 7: L-B-Front
        };

        double cosY = Math.Cos(yaw), sinY = Math.Sin(yaw);
        double cosP = Math.Cos(pitch), sinP = Math.Sin(pitch);
        double cosLx = Math.Cos(localRotX), sinLx = Math.Sin(localRotX);
        double cosLz = Math.Cos(localRotZ), sinLz = Math.Sin(localRotZ);

        var world = new Vec3[8];
        for (int i = 0; i < 8; i++)
        {
            double px = raw[i].X;
            double py = raw[i].Y;
            double pz = raw[i].Z;

            // Optional local limb swing around joint pivot
            if (Math.Abs(localRotX) > 1e-4 || Math.Abs(localRotZ) > 1e-4)
            {
                double lx = px - pivotX;
                double ly = py - pivotY;
                double lz = pz - pivotZ;

                // Rot X (forward/back swing)
                double ny = ly * cosLx - lz * sinLx;
                double nz = ly * sinLx + lz * cosLx;
                ly = ny; lz = nz;

                // Rot Z (slight relaxed arm splay)
                double nx = lx * cosLz - ly * sinLz;
                ny = lx * sinLz + ly * cosLz;
                lx = nx; ly = ny;

                px = lx + pivotX;
                py = ly + pivotY;
                pz = lz + pivotZ;
            }

            // World yaw around Y axis
            double rx = px * cosY + pz * sinY;
            double rz = -px * sinY + pz * cosY;

            // World pitch around X axis
            double ry = py * cosP - rz * sinP;
            double rz2 = py * sinP + rz * cosP;

            world[i] = new Vec3(rx, ry, rz2);
        }

        // Define 6 faces (TL, TR, BR, BL) in outward-facing winding + exact Mojang UV rects:
        // Front (+Z): 4, 5, 6, 7 -> UV (u0 + texD, v0 + texD, texW, texH)
        DrawFace(dst, zbuf, w, h, skin, world[4], world[5], world[6], world[7], u0 + texD, v0 + texD, texW, texH, camZ, focal, cx, cy, isOverlay);
        // Back (-Z): 1, 0, 3, 2 -> UV (u0 + texD + texW + texD, v0 + texD, texW, texH)
        DrawFace(dst, zbuf, w, h, skin, world[1], world[0], world[3], world[2], u0 + texD + texW + texD, v0 + texD, texW, texH, camZ, focal, cx, cy, isOverlay);
        // Right (-X, viewer's left): 0, 4, 7, 3 -> UV (u0, v0 + texD, texD, texH)
        DrawFace(dst, zbuf, w, h, skin, world[0], world[4], world[7], world[3], u0, v0 + texD, texD, texH, camZ, focal, cx, cy, isOverlay);
        // Left (+X, viewer's right): 5, 1, 2, 6 -> UV (u0 + texD + texW, v0 + texD, texD, texH)
        DrawFace(dst, zbuf, w, h, skin, world[5], world[1], world[2], world[6], u0 + texD + texW, v0 + texD, texD, texH, camZ, focal, cx, cy, isOverlay);
        // Top (-Y): 0, 1, 5, 4 -> UV (u0 + texD, v0, texW, texD)
        DrawFace(dst, zbuf, w, h, skin, world[0], world[1], world[5], world[4], u0 + texD, v0, texW, texD, camZ, focal, cx, cy, isOverlay);
        // Bottom (+Y): 7, 6, 2, 3 -> UV (u0 + texD + texW, v0, texW, texD)
        DrawFace(dst, zbuf, w, h, skin, world[7], world[6], world[2], world[3], u0 + texD + texW, v0, texW, texD, camZ, focal, cx, cy, isOverlay);
    }

    private static void DrawFace(
        byte[] dst, float[] zbuf, int w, int h, SkinData skin,
        Vec3 v0, Vec3 v1, Vec3 v2, Vec3 v3,
        int uvX, int uvY, int uvW, int uvH,
        double camZ, double focal, double cx, double cy,
        bool isOverlay)
    {
        // Outward normal via cross((v1-v0), (v3-v0))
        // Note: in our screen coords (X right, Y down, Z toward viewer), (v1-v0)=(+X), (v3-v0)=(+Y) => cross = (0,0,+1) toward viewer!
        double ax = v1.X - v0.X, ay = v1.Y - v0.Y, az = v1.Z - v0.Z;
        double bx = v3.X - v0.X, by = v3.Y - v0.Y, bz = v3.Z - v0.Z;
        double nx = ay * bz - az * by;
        double ny = az * bx - ax * bz;
        double nz = ax * by - ay * bx;

        // Back-face cull (keep faces pointing toward camera at (0, 0, +camZ))
        double viewX = -0.25 * (v0.X + v1.X + v2.X + v3.X);
        double viewY = -0.25 * (v0.Y + v1.Y + v2.Y + v3.Y);
        double viewZ = camZ - 0.25 * (v0.Z + v1.Z + v2.Z + v3.Z);
        if (nx * viewX + ny * viewY + nz * viewZ <= 0)
            return;

        // Normalize normal for soft studio directional lighting
        double nLen = Math.Sqrt(nx * nx + ny * ny + nz * nz);
        if (nLen < 1e-6) return;
        nx /= nLen; ny /= nLen; nz /= nLen;

        // Studio key light from top-front-left + gentle wrap ambient
        double ndotl = nx * -0.28 + ny * -0.58 + nz * 0.76;
        double shade = Math.Clamp(0.76 + Math.Max(0, ndotl) * 0.32, 0.72, 1.08);

        ProjVert Project(Vec3 v, double u, double tv)
        {
            double dz = camZ - v.Z;
            if (dz < 1.0) dz = 1.0;
            double invZ = 1.0 / dz;
            double sx = cx + v.X * focal * invZ;
            double sy = cy + v.Y * focal * invZ;
            return new ProjVert(sx, sy, invZ, u, tv);
        }

        var p0 = Project(v0, uvX, uvY);
        var p1 = Project(v1, uvX + uvW, uvY);
        var p2 = Project(v2, uvX + uvW, uvY + uvH);
        var p3 = Project(v3, uvX, uvY + uvH);

        RasterizeTriangle(dst, zbuf, w, h, skin, p0, p1, p2, uvX, uvY, uvW, uvH, shade, isOverlay);
        RasterizeTriangle(dst, zbuf, w, h, skin, p0, p2, p3, uvX, uvY, uvW, uvH, shade, isOverlay);
    }

    private static void RasterizeTriangle(
        byte[] dst, float[] zbuf, int w, int h, SkinData skin,
        ProjVert a, ProjVert b, ProjVert c,
        int uvMinX, int uvMinY, int uvW, int uvH,
        double shade, bool isOverlay)
    {
        double area = (b.Sx - a.Sx) * (c.Sy - a.Sy) - (b.Sy - a.Sy) * (c.Sx - a.Sx);
        if (Math.Abs(area) < 1e-4) return;
        double invArea = 1.0 / area;

        int minX = Math.Max(0, (int)Math.Floor(Math.Min(a.Sx, Math.Min(b.Sx, c.Sx))));
        int maxX = Math.Min(w - 1, (int)Math.Ceiling(Math.Max(a.Sx, Math.Max(b.Sx, c.Sx))));
        int minY = Math.Max(0, (int)Math.Floor(Math.Min(a.Sy, Math.Min(b.Sy, c.Sy))));
        int maxY = Math.Min(h - 1, (int)Math.Ceiling(Math.Max(a.Sy, Math.Max(b.Sy, c.Sy))));

        int uvMaxX = uvMinX + uvW - 1;
        int uvMaxY = uvMinY + uvH - 1;

        for (int py = minY; py <= maxY; py++)
        {
            double y = py + 0.5;
            int rowOff = py * w;
            for (int px = minX; px <= maxX; px++)
            {
                double x = px + 0.5;
                double w0 = ((b.Sx - x) * (c.Sy - y) - (b.Sy - y) * (c.Sx - x)) * invArea;
                double w1 = ((c.Sx - x) * (a.Sy - y) - (c.Sy - y) * (a.Sx - x)) * invArea;
                double w2 = 1.0 - w0 - w1;

                if (w0 < -1e-4 || w1 < -1e-4 || w2 < -1e-4) continue;

                float invZ = (float)(w0 * a.InvZ + w1 * b.InvZ + w2 * c.InvZ);
                int zIdx = rowOff + px;
                if (invZ <= zbuf[zIdx]) continue;

                // Perspective-correct UV interpolation
                double uOverZ = w0 * a.U * a.InvZ + w1 * b.U * b.InvZ + w2 * c.U * c.InvZ;
                double vOverZ = w0 * a.V * a.InvZ + w1 * b.V * b.InvZ + w2 * c.V * c.InvZ;
                int tx = Math.Clamp((int)Math.Floor(uOverZ / invZ), uvMinX, uvMaxX);
                int ty = Math.Clamp((int)Math.Floor(vOverZ / invZ), uvMinY, uvMaxY);

                var (r, g, bCol, alpha) = SampleSkin(skin, tx, ty);
                if (isOverlay)
                {
                    if (alpha < 16) continue;
                }
                else
                {
                    if (alpha == 0) continue;
                    alpha = 255;
                }

                if (!isOverlay || alpha >= 240)
                    zbuf[zIdx] = invZ;

                BlendPixel(dst, w, h, px, py,
                    ClampByte(r * shade), ClampByte(g * shade), ClampByte(bCol * shade), alpha);
            }
        }
    }

    #endregion

    #region Skin Decoding & Authentic Procedural Steve/Alex

    private static SkinData? DecodeSkin(byte[] pngBytes)
    {
        try
        {
            using var ms = new MemoryStream(pngBytes);
            var decoder = new PngBitmapDecoder(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.FirstOrDefault();
            if (frame == null || frame.PixelWidth < 64 || frame.PixelHeight < 32) return null;
            var fmt = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var pixels = new byte[fmt.PixelWidth * fmt.PixelHeight * 4];
            fmt.CopyPixels(pixels, fmt.PixelWidth * 4, 0);
            return new SkinData(pixels, fmt.PixelWidth, fmt.PixelHeight);
        }
        catch { return null; }
    }

    private static SkinData BuildProceduralSkin(bool alex)
    {
        var pixels = new byte[64 * 64 * 4];
        void FillRect(int x, int y, int rw, int rh, byte r, byte g, byte b, int noise = 0)
        {
            for (int py = y; py < y + rh; py++)
            {
                for (int px = x; px < x + rw; px++)
                {
                    int delta = noise > 0 ? (((px * 31 + py * 17) % (noise * 2 + 1)) - noise) : 0;
                    int idx = (py * 64 + px) * 4;
                    pixels[idx] = ClampByte(b + delta);
                    pixels[idx + 1] = ClampByte(g + delta);
                    pixels[idx + 2] = ClampByte(r + delta);
                    pixels[idx + 3] = 255;
                }
            }
        }

        var hair = alex ? (R: (byte)198, G: (byte)114, B: (byte)54) : (R: (byte)46, G: (byte)30, B: (byte)18);
        var skin = alex ? (R: (byte)236, G: (byte)194, B: (byte)158) : (R: (byte)198, G: (byte)145, B: (byte)108);
        var shirt = alex ? (R: (byte)108, G: (byte)156, B: (byte)64) : (R: (byte)22, G: (byte)162, B: (byte)168);
        var pants = alex ? (R: (byte)92, G: (byte)64, B: (byte)46) : (R: (byte)56, G: (byte)66, B: (byte)148);
        var shoe = (R: (byte)74, G: (byte)74, B: (byte)84);

        // Head — all 6 faces (Top, Bottom, Right, Front, Left, Back)
        FillRect(8, 0, 8, 8, hair.R, hair.G, hair.B, 8);      // Top
        FillRect(16, 0, 8, 8, skin.R, skin.G, skin.B, 4);     // Bottom (chin)
        FillRect(0, 8, 32, 8, skin.R, skin.G, skin.B, 5);     // All 4 sides base
        FillRect(8, 8, 8, 2, hair.R, hair.G, hair.B, 7);      // Forehead hair
        FillRect(8, 10, 1, 1, hair.R, hair.G, hair.B);
        FillRect(15, 10, 1, 1, hair.R, hair.G, hair.B);
        FillRect(0, 8, 8, 3, hair.R, hair.G, hair.B, 7);      // Right side hair
        FillRect(0, 11, 4, 3, hair.R, hair.G, hair.B, 6);
        FillRect(16, 8, 8, 3, hair.R, hair.G, hair.B, 7);     // Left side hair
        FillRect(20, 11, 4, 3, hair.R, hair.G, hair.B, 6);
        FillRect(24, 8, 8, 6, hair.R, hair.G, hair.B, 7);     // Back hair!
        if (alex) FillRect(24, 14, 8, 2, hair.R, hair.G, hair.B, 6);

        // Eyes, nose, mouth
        FillRect(9, 12, 1, 1, 245, 245, 245);
        FillRect(10, 12, 1, 1, alex ? (byte)78 : (byte)68, alex ? (byte)138 : (byte)62, alex ? (byte)60 : (byte)148);
        FillRect(13, 12, 1, 1, alex ? (byte)78 : (byte)68, alex ? (byte)138 : (byte)62, alex ? (byte)60 : (byte)148);
        FillRect(14, 12, 1, 1, 245, 245, 245);
        FillRect(11, 13, 2, 1, ClampByte(skin.R * 0.85), ClampByte(skin.G * 0.82), ClampByte(skin.B * 0.80));
        if (alex) FillRect(11, 14, 2, 1, 198, 136, 114);
        else { FillRect(10, 14, 4, 2, 92, 54, 34, 5); FillRect(11, 14, 2, 1, 138, 86, 62); }

        // Torso — all 6 faces
        FillRect(20, 16, 16, 4, shirt.R, shirt.G, shirt.B, 6); // Top + Bottom
        FillRect(16, 20, 24, 12, shirt.R, shirt.G, shirt.B, 8); // All 4 sides (Front, Back, L, R)
        FillRect(22, 20, 4, 2, skin.R, skin.G, skin.B); // Front collar
        FillRect(23, 22, 2, 1, ClampByte(shirt.R * 0.8), ClampByte(shirt.G * 0.8), ClampByte(shirt.B * 0.8));
        FillRect(16, 31, 24, 1, ClampByte(shirt.R * 0.78), ClampByte(shirt.G * 0.78), ClampByte(shirt.B * 0.78));

        // Right Arm (u0=40, v0=16) & Left Arm (u0=32, v0=48) — all 6 faces
        int aw = alex ? 3 : 4;
        void PaintArm(int u, int v)
        {
            FillRect(u + 4, v, aw, 4, shirt.R, shirt.G, shirt.B, 6);      // Shoulder top
            FillRect(u + 4 + aw, v, aw, 4, skin.R, skin.G, skin.B, 4);    // Hand bottom
            FillRect(u, v + 4, 4 + aw + 4 + aw, 12, skin.R, skin.G, skin.B, 5); // Skin arm
            FillRect(u, v + 4, 4 + aw + 4 + aw, 4, shirt.R, shirt.G, shirt.B, 7); // Sleeve
        }
        PaintArm(40, 16);
        PaintArm(32, 48);

        // Right Leg (u0=0, v0=16) & Left Leg (u0=16, v0=48) — all 6 faces
        void PaintLeg(int u, int v)
        {
            FillRect(u + 4, v, 4, 4, pants.R, pants.G, pants.B, 5);
            FillRect(u + 8, v, 4, 4, shoe.R, shoe.G, shoe.B, 4);
            FillRect(u, v + 4, 16, 12, pants.R, pants.G, pants.B, 7);
            FillRect(u, v + 14, 16, 2, shoe.R, shoe.G, shoe.B, 4);
        }
        PaintLeg(0, 16);
        PaintLeg(16, 48);

        return new SkinData(pixels, 64, 64);
    }

    private static (byte R, byte G, byte B, byte A) SampleSkin(SkinData skin, int x, int y)
    {
        if (x < 0 || y < 0 || x >= skin.Width || y >= skin.Height) return (0, 0, 0, 0);
        int idx = (y * skin.Width + x) * 4;
        return (skin.Pixels[idx + 2], skin.Pixels[idx + 1], skin.Pixels[idx], skin.Pixels[idx + 3]);
    }

    private static void BlendPixel(byte[] dst, int w, int h, int x, int y, byte r, byte g, byte b, byte a)
    {
        if (x < 0 || y < 0 || x >= w || y >= h || a == 0) return;
        int idx = (y * w + x) * 4;
        if (a == 255 || dst[idx + 3] == 0)
        {
            dst[idx] = b; dst[idx + 1] = g; dst[idx + 2] = r; dst[idx + 3] = a;
            return;
        }
        double alpha = a / 255.0;
        dst[idx] = (byte)(b * alpha + dst[idx] * (1 - alpha));
        dst[idx + 1] = (byte)(g * alpha + dst[idx + 1] * (1 - alpha));
        dst[idx + 2] = (byte)(r * alpha + dst[idx + 2] * (1 - alpha));
        dst[idx + 3] = (byte)Math.Min(255, dst[idx + 3] + a);
    }

    private static void DrawSoftShadowEllipse(byte[] dst, int w, int h, double cx, double cy, double rx, double ry, byte maxAlpha)
    {
        int x0 = Math.Max(0, (int)(cx - rx));
        int x1 = Math.Min(w - 1, (int)(cx + rx));
        int y0 = Math.Max(0, (int)(cy - ry));
        int y1 = Math.Min(h - 1, (int)(cy + ry));
        for (int y = y0; y <= y1; y++)
        {
            for (int x = x0; x <= x1; x++)
            {
                double nx = (x - cx) / rx;
                double ny = (y - cy) / ry;
                double d2 = nx * nx + ny * ny;
                if (d2 >= 1.0) continue;
                byte a = (byte)(maxAlpha * (1.0 - d2) * (1.0 - d2));
                BlendPixel(dst, w, h, x, y, 0, 0, 0, a);
            }
        }
    }

    private static byte ClampByte(double v) => (byte)Math.Clamp((int)Math.Round(v), 0, 255);

    #endregion
}
