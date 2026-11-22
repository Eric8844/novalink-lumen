using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Windows.UI;

namespace NovaLink.Lumen.Controls;

internal static class ModernBackdropScene
{
    // 浅色模式的互动元素状态：尘埃粒子 + 点击涟漪
    private struct Ripple { public float X, Y, Age; }
    private static readonly System.Collections.Generic.List<Ripple> _ripples = new();
    private static float[]? _dustX, _dustY, _dustVX, _dustVY;
    private static float _lastT = -1f;

    /// <summary>点击时在归一化坐标处产生一圈涟漪（仅浅色模式绘制）。</summary>
    public static void AddRipple(float nx, float ny)
    {
        if (_ripples.Count > 12) _ripples.RemoveAt(0);
        _ripples.Add(new Ripple { X = nx, Y = ny, Age = 0f });
    }
    public static void Draw(CanvasDrawingSession ds, float width, float height, float t,
        float pointerX, float pointerY, float pointerStrength, bool light = false)
    {
        if (light)
        {
            DrawLight(ds, width, height, t, pointerX, pointerY, pointerStrength);
            return;
        }

        var baseBrush = new CanvasLinearGradientBrush(ds, new CanvasGradientStop[]
        {
            new(0.00f, Color.FromArgb(255, 20, 28, 46)),
            new(0.50f, Color.FromArgb(255, 12, 18, 32)),
            new(1.00f, Color.FromArgb(255, 6, 9, 16))
        })
        { StartPoint = new Vector2(0, 0), EndPoint = new Vector2(width * 0.30f, height) };
        ds.FillRectangle(0, 0, width, height, baseBrush);
        baseBrush.Dispose();

        DrawBlob(ds, width, height, 0.20f + 0.06f * MathF.Sin(t * 0.11f) + pointerX * 0.02f,
            0.16f + 0.06f * MathF.Cos(t * 0.09f) + pointerY * 0.02f, 0.72f, Color.FromArgb(120, 58, 118, 255));
        DrawBlob(ds, width, height, 0.80f + 0.06f * MathF.Cos(t * 0.07f) - pointerX * 0.02f,
            0.60f + 0.07f * MathF.Sin(t * 0.13f) - pointerY * 0.02f, 0.64f, Color.FromArgb(104, 26, 205, 190));
        DrawBlob(ds, width, height, 0.52f + 0.05f * MathF.Sin(t * 0.05f + 1.7f),
            0.92f + 0.04f * MathF.Cos(t * 0.06f + 0.9f), 0.56f, Color.FromArgb(92, 132, 96, 255));
        DrawBlob(ds, width, height, 0.36f + 0.05f * MathF.Cos(t * 0.08f + 2.4f),
            0.70f + 0.05f * MathF.Sin(t * 0.10f + 1.1f), 0.34f, Color.FromArgb(78, 255, 138, 92));
        DrawBlob(ds, width, height, 0.66f + 0.05f * MathF.Sin(t * 0.06f + 3.1f),
            0.30f + 0.05f * MathF.Cos(t * 0.12f + 0.4f), 0.30f, Color.FromArgb(70, 236, 96, 200));

        var glow = new CanvasRadialGradientBrush(ds, new CanvasGradientStop[]
        {
            new(0.00f, Color.FromArgb(56, 150, 205, 255)),
            new(0.45f, Color.FromArgb(22, 90, 150, 220)),
            new(1.00f, Color.FromArgb(0, 0, 0, 0))
        })
        {
            Center = new Vector2(width * pointerX, height * pointerY),
            RadiusX = Math.Max(width, height) * (0.30f + 0.10f * pointerStrength),
            RadiusY = Math.Max(width, height) * (0.30f + 0.10f * pointerStrength)
        };
        ds.FillRectangle(0, 0, width, height, glow);
        glow.Dispose();
    }

    /// <summary>浅色模式专用背景：晨光白 → 淡蓝的柔和渐变 + 淡彩光斑，不用深空底色。</summary>
    private static void DrawLight(CanvasDrawingSession ds, float width, float height, float t,
        float pointerX, float pointerY, float pointerStrength)
    {
        var baseBrush = new CanvasLinearGradientBrush(ds, new CanvasGradientStop[]
        {
            new(0.00f, Color.FromArgb(255, 246, 250, 255)),
            new(0.45f, Color.FromArgb(255, 236, 244, 253)),
            new(1.00f, Color.FromArgb(255, 226, 236, 250))
        })
        { StartPoint = new Vector2(0, 0), EndPoint = new Vector2(width * 0.30f, height) };
        ds.FillRectangle(0, 0, width, height, baseBrush);
        baseBrush.Dispose();

        // 淡彩光斑：低饱和度、高明度，像日光透过窗子。
        DrawBlob(ds, width, height, 0.18f + 0.05f * MathF.Sin(t * 0.10f) + pointerX * 0.02f,
            0.14f + 0.05f * MathF.Cos(t * 0.08f) + pointerY * 0.02f, 0.78f, Color.FromArgb(120, 255, 226, 168));
        DrawBlob(ds, width, height, 0.82f + 0.05f * MathF.Cos(t * 0.07f) - pointerX * 0.02f,
            0.58f + 0.06f * MathF.Sin(t * 0.11f) - pointerY * 0.02f, 0.70f, Color.FromArgb(110, 168, 214, 255));
        DrawBlob(ds, width, height, 0.50f + 0.04f * MathF.Sin(t * 0.05f + 1.7f),
            0.94f + 0.03f * MathF.Cos(t * 0.06f + 0.9f), 0.62f, Color.FromArgb(96, 200, 236, 226));
        DrawBlob(ds, width, height, 0.34f + 0.04f * MathF.Cos(t * 0.09f + 2.4f),
            0.72f + 0.04f * MathF.Sin(t * 0.10f + 1.1f), 0.38f, Color.FromArgb(86, 255, 190, 176));
        DrawBlob(ds, width, height, 0.68f + 0.04f * MathF.Sin(t * 0.06f + 3.1f),
            0.28f + 0.04f * MathF.Cos(t * 0.12f + 0.4f), 0.34f, Color.FromArgb(78, 232, 200, 255));

        // 指针处一团极淡的暖光，增强“光照感”而不抢内容。
        var glow = new CanvasRadialGradientBrush(ds, new CanvasGradientStop[]
        {
            new(0.00f, Color.FromArgb(64, 255, 246, 224)),
            new(0.50f, Color.FromArgb(24, 255, 236, 200)),
            new(1.00f, Color.FromArgb(0, 255, 255, 255))
        })
        {
            Center = new Vector2(width * pointerX, height * pointerY),
            RadiusX = Math.Max(width, height) * (0.34f + 0.10f * pointerStrength),
            RadiusY = Math.Max(width, height) * (0.34f + 0.10f * pointerStrength)
        };
        ds.FillRectangle(0, 0, width, height, glow);

        DrawInteraction(ds, width, height, t, pointerX, pointerY);
        glow.Dispose();
    }
    /// <summary>浅色模式的互动层：漂浮尘埃（被鼠标推开）+ 点击涟漪。</summary>
    private static void DrawInteraction(CanvasDrawingSession ds, float width, float height, float t,
        float pointerX, float pointerY)
    {
        const int count = 90;
        if (_dustX is null || _dustX.Length != count)
        {
            var rnd = new Random(20261121);
            _dustX = new float[count]; _dustY = new float[count];
            _dustVX = new float[count]; _dustVY = new float[count];
            for (var i = 0; i < count; i++)
            {
                _dustX[i] = (float)rnd.NextDouble();
                _dustY[i] = (float)rnd.NextDouble();
                _dustVX[i] = (float)(rnd.NextDouble() - 0.5) * 0.012f;
                _dustVY[i] = (float)(rnd.NextDouble() - 0.5) * 0.010f;
            }
            _lastT = t;
        }

        var dt = _lastT < 0 ? 0f : Math.Clamp(t - _lastT, 0f, 0.2f);
        _lastT = t;

        var px = pointerX * width;
        var py = pointerY * height;
        var radius = Math.Max(width, height) * 0.16f;

        for (var i = 0; i < count; i++)
        {
            _dustX[i] += _dustVX[i] * dt;
            _dustY[i] += _dustVY[i] * dt;

            var dx = _dustX[i] * width - px;
            var dy = _dustY[i] * height - py;
            var dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < radius && dist > 0.01f)
            {
                var push = (1f - dist / radius) * 40f * dt;
                _dustX[i] += dx / dist * push / Math.Max(1f, width);
                _dustY[i] += dy / dist * push / Math.Max(1f, height);
            }

            if (_dustX[i] < -0.02f) _dustX[i] = 1.02f;
            if (_dustX[i] > 1.02f) _dustX[i] = -0.02f;
            if (_dustY[i] < -0.02f) _dustY[i] = 1.02f;
            if (_dustY[i] > 1.02f) _dustY[i] = -0.02f;

            var x = _dustX[i] * width;
            var y = _dustY[i] * height;
            var near = Math.Clamp(1f - dist / (radius * 1.6f), 0f, 1f);
            var alpha = (byte)Math.Clamp(70 + 150 * near, 0, 230);
            ds.FillCircle(x, y, 1.1f + 1.6f * near, Color.FromArgb(alpha, 255, 252, 240));
        }

        for (var i = _ripples.Count - 1; i >= 0; i--)
        {
            var r = _ripples[i];
            r.Age += dt;
            if (r.Age > 1.1f) { _ripples.RemoveAt(i); continue; }
            _ripples[i] = r;

            var progress = r.Age / 1.1f;
            var ringRadius = Math.Max(width, height) * (0.02f + 0.16f * progress);
            var ringAlpha = (byte)Math.Clamp(150 * (1f - progress), 0, 255);
            ds.DrawCircle(r.X * width, r.Y * height, ringRadius,
                Color.FromArgb(ringAlpha, 255, 236, 200), 2f + 2.5f * (1f - progress));
        }
    }
    private static void DrawBlob(CanvasDrawingSession ds, float width, float height,
        float cx, float cy, float scale, Color color)
    {
        var brush = new CanvasRadialGradientBrush(ds, new CanvasGradientStop[]
        {
            new(0.00f, color),
            new(0.55f, Color.FromArgb((byte)(color.A * 0.45), color.R, color.G, color.B)),
            new(1.00f, Color.FromArgb(0, color.R, color.G, color.B))
        })
        {
            Center = new Vector2(width * cx, height * cy),
            RadiusX = Math.Max(width, height) * scale,
            RadiusY = Math.Max(width, height) * scale
        };
        ds.FillRectangle(0, 0, width, height, brush);
        brush.Dispose();
    }
}
