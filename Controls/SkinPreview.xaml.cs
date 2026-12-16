using System;
using System.Collections.Generic;
using CometLauncher.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;

namespace CometLauncher.Controls;

/// <summary>皮肤 3D 预览：按 Minecraft 的方块模型（头 8x8x8 / 身 8x12x4 / 四肢 4x12x4）。</summary>
public sealed partial class SkinPreview : UserControl
{
    private readonly record struct Vec3(double X, double Y, double Z);
    private readonly record struct Vec2(double U, double V);
    private readonly record struct Vertex(double X, double Y, double Z, double U, double V);

    /// <summary>带 UV 的四边形面：A→B→C→D 顺时针，UV 与顶点一一对应（UV 坐标按 64x64 皮肤写）</summary>
    private readonly record struct FaceQuad(Vec3 A, Vec3 B, Vec3 C, Vec3 D,
                                            Vec2 Ua, Vec2 Ub, Vec2 Uc, Vec2 Ud);

    /// <summary>现代皮肤（64x64 起）：本体 + 左右四肢</summary>
    private static readonly FaceQuad[] ModernBaseFaces = BuildModernBaseFaces();

    /// <summary>老皮肤（64x32）：左侧直接镜像右侧</summary>
    private static readonly FaceQuad[] LegacyBaseFaces = BuildLegacyBaseFaces();

    private static readonly FaceQuad[] OverlayFaces = BuildOverlayFaces();

    private SkinTexture? _texture;
    private byte[] _frame = Array.Empty<byte>();
    private double[] _depth = Array.Empty<double>();
    private int _pxW, _pxH;

    private double _yaw, _pitch;      // 默认正面朝前，只有用户拖动才改
    private bool _dragging;
    private double _dragX, _dragY;
    private long _lastRenderMs;
    private WriteableBitmap? _bitmap;

    public SkinPreview()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            PrepareBuffer();
            Render();
        };

        // 按住拖动可以自己转：想看清侧面就扒拉一下，松手停在当前角度
        PointerPressed += OnPointerPressed;
        PointerMoved += OnPointerMoved;
        PointerReleased += OnPointerReleased;
        PointerCaptureLost += (_, _) => _dragging = false;
        PointerCanceled += (_, _) => _dragging = false;
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_texture == null) return;

        var p = e.GetCurrentPoint(this);
        _dragging = true;
        _dragX = p.Position.X;
        _dragY = p.Position.Y;
        CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;   // 头部跟随只由 SaoLeftInfo 驱动，避免两处各算一遍导致抖动

        var p = e.GetCurrentPoint(this);
        var dx = p.Position.X - _dragX;
        var dy = p.Position.Y - _dragY;
        _dragX = p.Position.X;
        _dragY = p.Position.Y;

        // 按住往右拖 = 正面往右走（跟「抓着转」一致）：dx 为正时 yaw 增大
        _yaw = (_yaw + dx * 0.45) % 360;
        if (_yaw < 0) _yaw += 360;

        // 往下拖时 pitch 递减，范围 -89..89
        _pitch = Math.Clamp(_pitch - dy * 0.3, -89, 89);

        // 重绘节流 ~60fps
        RenderThrottled();
        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleasePointerCapture(e.Pointer);
        e.Handled = true;
    }

    // ================= 对外 =================

    /// <summary>皮肤纹理还没到（或取不到）时显示的占位字母</summary>
    public void SetLetter(string letter)
    {
        Placeholder.Text = string.IsNullOrEmpty(letter) ? "?" : letter;
        Placeholder.Visibility = Visibility.Visible;
        FrameImage.Visibility = Visibility.Collapsed;
    }

    /// <summary>设置皮肤纹理；传 null 退回占位字母</summary>
    public void SetSkin(SkinTexture? texture)
    {
        _texture = texture;

        if (texture == null)
        {
            FrameImage.Visibility = Visibility.Collapsed;
            Placeholder.Visibility = Visibility.Visible;
            return;
        }

        Placeholder.Visibility = Visibility.Collapsed;
        FrameImage.Visibility = Visibility.Visible;
        PrepareBuffer();
        Render();
    }

    /// <summary>把视角摆回正面</summary>
    public void ResetView()
    {
        // 已经是正面就不用重画：菜单每次打开都会调这里，重画一次全像素不便宜
        if (_yaw == 0 && _pitch == 0 && _bitmap != null) return;

        _yaw = 0;
        _pitch = 0;
        _lastRenderMs = 0;
        Render();
    }

    // ================= 渲染 =================

    private void PrepareBuffer()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var w = (int)Math.Round(ActualWidth * scale);
        var h = (int)Math.Round(ActualHeight * scale);
        if (w < 8 || h < 8) return;

        if (w == _pxW && h == _pxH) return;
        _pxW = w;
        _pxH = h;
        _frame = new byte[w * h * 4];
        _depth = new double[w * h];
    }

    /// <summary>PointerMoved 的节流入口（≤60fps）</summary>
    private void RenderThrottled()
    {
        var now = Environment.TickCount64;
        if (now - _lastRenderMs < 16) return;
        _lastRenderMs = now;
        Render();
    }

    private void Render()
    {
        if (_texture == null || _pxW < 8 || _pxH < 8) return;

        Array.Clear(_frame);
        Array.Fill(_depth, double.NegativeInfinity);

        // 模型尺寸 16×32（含手臂），画布留 17×35 余量
        var zoom = Math.Min(_pxW / 17.0, _pxH / 35.0);
        var cx = _pxW / 2.0;
        var cy = _pxH * 0.47;
        const double camDist = 75.0;

        DrawGroundShadow(cx, cy, zoom);

        var yaw = _yaw * Math.PI / 180.0;
        var pitch = _pitch * Math.PI / 180.0;
        var cyaw = Math.Cos(yaw);
        var syaw = Math.Sin(yaw);
        var cpit = Math.Cos(pitch);
        var spit = Math.Sin(pitch);

        // 64x32 老皮肤：左侧肢体靠镜像，没有第二层
        var legacy = _texture.Height < 64;
        DrawFaces(legacy ? LegacyBaseFaces : ModernBaseFaces, false, cyaw, syaw, cpit, spit, camDist, zoom, cx, cy);

        if (!legacy)
            DrawFaces(OverlayFaces, true, cyaw, syaw, cpit, spit, camDist, zoom, cx, cy);

        Upload();
    }

    private void DrawFaces(FaceQuad[] faces, bool overlay,
                           double cyaw, double syaw, double cpit, double spit,
                           double camDist, double zoom, double cx, double cy)
    {
        foreach (var face in faces)
        {
            var a = Project(face.A, face.Ua, cyaw, syaw, cpit, spit, camDist, zoom, cx, cy);
            var b = Project(face.B, face.Ub, cyaw, syaw, cpit, spit, camDist, zoom, cx, cy);
            var c = Project(face.C, face.Uc, cyaw, syaw, cpit, spit, camDist, zoom, cx, cy);
            var d = Project(face.D, face.Ud, cyaw, syaw, cpit, spit, camDist, zoom, cx, cy);

            // 同一个四边形的两个三角形共用一个亮度系数
            var shade = ShadeOf(face);
            DrawTriangle(a, b, c, overlay, shade);
            DrawTriangle(a, c, d, overlay, shade);
        }
    }

    /// <summary>固定方向光（左上前方）</summary>
    private static readonly Vec3 LightDir = Normalize(new Vec3(-0.38, -0.52, 0.76));

    private static Vec3 Normalize(Vec3 v)
    {
        var len = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return len < 1e-9 ? v : new Vec3(v.X / len, v.Y / len, v.Z / len);
    }

    /// <summary>面法线与光源夹角决定亮度</summary>
    private static double ShadeOf(FaceQuad face)
    {
        var ux = face.B.X - face.A.X;
        var uy = face.B.Y - face.A.Y;
        var uz = face.B.Z - face.A.Z;
        var vx = face.C.X - face.A.X;
        var vy = face.C.Y - face.A.Y;
        var vz = face.C.Z - face.A.Z;

        var n = Normalize(new Vec3(uy * vz - uz * vy, uz * vx - ux * vz, ux * vy - uy * vx));
        var dot = Math.Abs(n.X * LightDir.X + n.Y * LightDir.Y + n.Z * LightDir.Z);

        // 0.62 是环境光底噪，剩下的按受光程度给：正面最亮、侧面暗一档、顶面居中
        return 0.62 + 0.38 * dot;
    }

    /// <summary>脚下一圈很淡的椭圆投影</summary>
    private void DrawGroundShadow(double cx, double cy, double zoom)
    {
        var feet = cy + 16.8 * zoom;
        var rx = 7.6 * zoom;
        var ry = 2.3 * zoom;

        var y0 = Math.Max(0, (int)(feet - ry));
        var y1 = Math.Min(_pxH - 1, (int)(feet + ry));
        var x0 = Math.Max(0, (int)(cx - rx));
        var x1 = Math.Min(_pxW - 1, (int)(cx + rx));

        for (var y = y0; y <= y1; y++)
        {
            var dy = (y - feet) / ry;
            for (var x = x0; x <= x1; x++)
            {
                var dx = (x - cx) / rx;
                var t = dx * dx + dy * dy;
                if (t >= 1) continue;

                // 位图是预乘 alpha：黑色只写 alpha 通道就是正确的半透明黑影
                var a = (byte)(64 * (1 - t) * (1 - t));
                var di = (y * _pxW + x) * 4;
                if (_frame[di + 3] < a) _frame[di + 3] = a;
            }
        }
    }

    private static Vertex Project(Vec3 p, Vec2 uv, double cyaw, double syaw, double cpit, double spit,
                                  double camDist, double zoom, double cx, double cy)
    {
        // 绕 Y 轴转
        var x = p.X * cyaw + p.Z * syaw;
        var z = -p.X * syaw + p.Z * cyaw;

        // 再绕 X 轴俯仰
        var y = p.Y * cpit - z * spit;
        var z2 = p.Y * spit + z * cpit;

        var f = camDist / (camDist - z2);          // 轻微透视，近了稍微变大
        return new Vertex(cx + x * f * zoom, cy + y * f * zoom, z2, uv.U, uv.V);
    }

    /// <summary>扫描线填充带 UV 的三角形；overlay=true 时做 alpha 混合且不写深度</summary>
    private void DrawTriangle(Vertex a, Vertex b, Vertex c, bool overlay, double shade)
    {
        var tex = _texture!;
        var tw = tex.Width;
        var th = tex.Height;

        // UV 按 64×64 计算，兼容 HD 与 64×32 皮肤
        var su = tw / 64.0;
        var sv = th >= 64 ? th / 64.0 : 1.0;

        var area = (b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y);
        if (Math.Abs(area) < 1e-7) return;
        var invArea = 1.0 / area;

        var minX = Math.Max(0, (int)Math.Floor(Math.Min(a.X, Math.Min(b.X, c.X))));
        var maxX = Math.Min(_pxW - 1, (int)Math.Ceiling(Math.Max(a.X, Math.Max(b.X, c.X))));
        var minY = Math.Max(0, (int)Math.Floor(Math.Min(a.Y, Math.Min(b.Y, c.Y))));
        var maxY = Math.Min(_pxH - 1, (int)Math.Ceiling(Math.Max(a.Y, Math.Max(b.Y, c.Y))));
        if (minX > maxX || minY > maxY) return;

        for (var y = minY; y <= maxY; y++)
        {
            var py = y + 0.5;
            var row = y * _pxW;

            for (var x = minX; x <= maxX; x++)
            {
                var px = x + 0.5;

                var w0 = ((b.X - px) * (c.Y - py) - (c.X - px) * (b.Y - py)) * invArea;
                var w1 = ((c.X - px) * (a.Y - py) - (a.X - px) * (c.Y - py)) * invArea;
                var w2 = 1.0 - w0 - w1;
                if (w0 < 0 || w1 < 0 || w2 < 0) continue;

                var depth = w0 * a.Z + w1 * b.Z + w2 * c.Z;
                var idx = row + x;
                if (depth <= _depth[idx]) continue;             // 深度测试：只留更靠前的

                var u = (w0 * a.U + w1 * b.U + w2 * c.U) * su;
                var v = (w0 * a.V + w1 * b.V + w2 * c.V) * sv;

                var tx = (int)u;
                var ty = (int)v;
                if (tx < 0 || ty < 0 || tx >= tw || ty >= th) continue;

                var ti = (ty * tw + tx) * 4;
                var alpha = tex.Bgra[ti + 3];
                if (alpha < 8) continue;

                // 按面朝向压亮度
                var cb = (byte)(tex.Bgra[ti] * shade);
                var cg = (byte)(tex.Bgra[ti + 1] * shade);
                var cr = (byte)(tex.Bgra[ti + 2] * shade);

                var di = idx * 4;
                if (!overlay || alpha >= 250)
                {
                    _frame[di] = cb;
                    _frame[di + 1] = cg;
                    _frame[di + 2] = cr;
                    _frame[di + 3] = 255;
                }
                else
                {
                    var s = alpha / 255.0;
                    var inv = 1.0 - s;
                    _frame[di] = (byte)(cb * s + _frame[di] * inv);
                    _frame[di + 1] = (byte)(cg * s + _frame[di + 1] * inv);
                    _frame[di + 2] = (byte)(cr * s + _frame[di + 2] * inv);
                    _frame[di + 3] = (byte)Math.Min(255, _frame[di + 3] + alpha);
                }

                if (!overlay) _depth[idx] = depth;
            }
        }
    }

    /// <summary>就地刷新 WriteableBitmap：同一块像素缓冲反复写 + Invalidate。</summary>
    private void Upload()
    {
        if (_pxW < 8 || _pxH < 8) return;
        if (_frame.Length != _pxW * _pxH * 4) return;

        if (_bitmap == null || _bitmap.PixelWidth != _pxW || _bitmap.PixelHeight != _pxH)
        {
            _bitmap = new WriteableBitmap(_pxW, _pxH);
            FrameImage.Source = _bitmap;
        }

        using (var stream = _bitmap.PixelBuffer.AsStream())
            stream.Write(_frame, 0, _frame.Length);

        _bitmap.Invalidate();
    }

    // ================= 模型数据 =================

    private static Rect R(double u, double v, double w, double h) => new(u, v, w, h);

    private static FaceQuad[] BuildModernBaseFaces()
    {
        var faces = new List<FaceQuad>();
        AddBody(faces);
        AddRightLimbs(faces);
        AddLeftLimbs(faces);
        return faces.ToArray();
    }

    /// <summary>64x32：左臂左腿由右侧镜像得来</summary>
    private static FaceQuad[] BuildLegacyBaseFaces()
    {
        var faces = new List<FaceQuad>();
        AddBody(faces);

        var right = new List<FaceQuad>();
        AddRightLimbs(right);
        faces.AddRange(right);

        foreach (var face in right)
            faces.Add(MirrorX(face));

        return faces.ToArray();
    }

    /// <summary>头 / 身体</summary>
    private static void AddBody(List<FaceQuad> faces)
    {
        // 头 8x8x8（y -16..-8）
        AddBox(faces, -4, -16, -4, 4, -8, 4,
            R(8, 8, 8, 8), R(24, 8, 8, 8), R(0, 8, 8, 8), R(16, 8, 8, 8),
            R(8, 0, 8, 8), R(16, 0, 8, 8));

        // 身体 8x12x4（y -8..4）
        AddBox(faces, -4, -8, -2, 4, 4, 2,
            R(20, 20, 8, 12), R(32, 20, 8, 12), R(16, 20, 4, 12), R(28, 20, 4, 12),
            R(20, 16, 8, 4), R(28, 16, 8, 4));
    }

    /// <summary>右侧的胳膊和腿（x 为负的一侧）</summary>
    private static void AddRightLimbs(List<FaceQuad> faces)
    {
        // 右胳膊（x -8..-4）
        AddBox(faces, -8, -8, -2, -4, 4, 2,
            R(44, 20, 4, 12), R(52, 20, 4, 12), R(40, 20, 4, 12), R(48, 20, 4, 12),
            R(44, 16, 4, 4), R(48, 16, 4, 4));

        // 右腿（x -4..0，y 4..16）
        AddBox(faces, -4, 4, -2, 0, 16, 2,
            R(4, 20, 4, 12), R(12, 20, 4, 12), R(0, 20, 4, 12), R(8, 20, 4, 12),
            R(4, 16, 4, 4), R(8, 16, 4, 4));
    }

    /// <summary>左侧的胳膊和腿（64x64 皮肤）</summary>
    private static void AddLeftLimbs(List<FaceQuad> faces)
    {
        // 左胳膊（x 4..8）
        AddBox(faces, 4, -8, -2, 8, 4, 2,
            R(36, 52, 4, 12), R(44, 52, 4, 12), R(32, 52, 4, 12), R(40, 52, 4, 12),
            R(36, 48, 4, 4), R(40, 48, 4, 4));

        // 左腿（x 0..4）
        AddBox(faces, 0, 4, -2, 4, 16, 2,
            R(20, 52, 4, 12), R(28, 52, 4, 12), R(16, 52, 4, 12), R(24, 52, 4, 12),
            R(20, 48, 4, 4), R(24, 48, 4, 4));
    }

    /// <summary>把一个面沿 x=0 镜像，按 B,A,D,C 重排顶点</summary>
    private static FaceQuad MirrorX(FaceQuad f)
    {
        var min = Math.Min(Math.Min(f.Ua.U, f.Ub.U), Math.Min(f.Uc.U, f.Ud.U));
        var max = Math.Max(Math.Max(f.Ua.U, f.Ub.U), Math.Max(f.Uc.U, f.Ud.U));
        Vec2 Flip(Vec2 v) => new(min + max - v.U, v.V);

        return new FaceQuad(
            new Vec3(-f.B.X, f.B.Y, f.B.Z), new Vec3(-f.A.X, f.A.Y, f.A.Z),
            new Vec3(-f.D.X, f.D.Y, f.D.Z), new Vec3(-f.C.X, f.C.Y, f.C.Z),
            Flip(f.Ub), Flip(f.Ua), Flip(f.Ud), Flip(f.Uc));
    }

    /// <summary>第二层：帽子 / 外套 / 袖子 / 裤腿，各比本体大 0.5 单位</summary>
    private static FaceQuad[] BuildOverlayFaces()
    {
        var faces = new List<FaceQuad>();

        AddBox(faces, -4.5, -16.5, -4.5, 4.5, -7.5, 4.5,
            R(40, 8, 8, 8), R(56, 8, 8, 8), R(32, 8, 8, 8), R(48, 8, 8, 8),
            R(40, 0, 8, 8), R(48, 0, 8, 8));

        AddBox(faces, -4.5, -8.5, -2.5, 4.5, 4.5, 2.5,
            R(20, 36, 8, 12), R(32, 36, 8, 12), R(16, 36, 4, 12), R(28, 36, 4, 12),
            R(20, 32, 8, 4), R(28, 32, 8, 4));

        AddBox(faces, -8.5, -8.5, -2.5, -3.5, 4.5, 2.5,
            R(44, 36, 4, 12), R(52, 36, 4, 12), R(40, 36, 4, 12), R(48, 36, 4, 12),
            R(44, 32, 4, 4), R(48, 32, 4, 4));

        AddBox(faces, 3.5, -8.5, -2.5, 8.5, 4.5, 2.5,
            R(52, 52, 4, 12), R(60, 52, 4, 12), R(48, 52, 4, 12), R(56, 52, 4, 12),
            R(52, 48, 4, 4), R(56, 48, 4, 4));

        AddBox(faces, -4.5, 3.5, -2.5, 0.5, 16.5, 2.5,
            R(4, 36, 4, 12), R(12, 36, 4, 12), R(0, 36, 4, 12), R(8, 36, 4, 12),
            R(4, 32, 4, 4), R(8, 32, 4, 4));

        AddBox(faces, -0.5, 3.5, -2.5, 4.5, 16.5, 2.5,
            R(4, 52, 4, 12), R(12, 52, 4, 12), R(0, 52, 4, 12), R(8, 52, 4, 12),
            R(4, 48, 4, 4), R(8, 48, 4, 4));

        return faces.ToArray();
    }

    private static void AddBox(List<FaceQuad> faces,
                               double x0, double y0, double z0, double x1, double y1, double z1,
                               Rect front, Rect back, Rect right, Rect left, Rect top, Rect bottom)
    {
        // 前 (z1)
        faces.Add(new FaceQuad(
            new Vec3(x0, y0, z1), new Vec3(x1, y0, z1), new Vec3(x1, y1, z1), new Vec3(x0, y1, z1),
            new Vec2(front.Left, front.Top), new Vec2(front.Right, front.Top),
            new Vec2(front.Right, front.Bottom), new Vec2(front.Left, front.Bottom)));

        // 后 (z0)：左右镜像
        faces.Add(new FaceQuad(
            new Vec3(x1, y0, z0), new Vec3(x0, y0, z0), new Vec3(x0, y1, z0), new Vec3(x1, y1, z0),
            new Vec2(back.Left, back.Top), new Vec2(back.Right, back.Top),
            new Vec2(back.Right, back.Bottom), new Vec2(back.Left, back.Bottom)));

        // +X 一侧 = 角色的左边 → 用皮肤图里标「left」的那块
        faces.Add(new FaceQuad(
            new Vec3(x1, y0, z1), new Vec3(x1, y0, z0), new Vec3(x1, y1, z0), new Vec3(x1, y1, z1),
            new Vec2(left.Left, left.Top), new Vec2(left.Right, left.Top),
            new Vec2(left.Right, left.Bottom), new Vec2(left.Left, left.Bottom)));

        // -X 一侧 = 角色的右边 → 用皮肤图里标「right」的那块
        faces.Add(new FaceQuad(
            new Vec3(x0, y0, z0), new Vec3(x0, y0, z1), new Vec3(x0, y1, z1), new Vec3(x0, y1, z0),
            new Vec2(right.Left, right.Top), new Vec2(right.Right, right.Top),
            new Vec2(right.Right, right.Bottom), new Vec2(right.Left, right.Bottom)));

        // 顶 (y0)
        faces.Add(new FaceQuad(
            new Vec3(x0, y0, z0), new Vec3(x1, y0, z0), new Vec3(x1, y0, z1), new Vec3(x0, y0, z1),
            new Vec2(top.Left, top.Top), new Vec2(top.Right, top.Top),
            new Vec2(top.Right, top.Bottom), new Vec2(top.Left, top.Bottom)));

        // 底 (y1)
        faces.Add(new FaceQuad(
            new Vec3(x0, y1, z1), new Vec3(x1, y1, z1), new Vec3(x1, y1, z0), new Vec3(x0, y1, z0),
            new Vec2(bottom.Left, bottom.Top), new Vec2(bottom.Right, bottom.Top),
            new Vec2(bottom.Right, bottom.Bottom), new Vec2(bottom.Left, bottom.Bottom)));
    }
}
