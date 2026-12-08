using System;
using Godot;

namespace BusDriver.UI;

/// <summary>
/// Responsive UI metrics for the 1920×1080 design baseline (docs/ui-development-plan.md §3.1).
///
/// <para><b>Responsive plan A:</b> the UI is laid out in 1920×1080 design pixels; at runtime
/// <see cref="Scale"/> = <c>clamp(viewportHeight / 1080, 0.75, 2.0)</c> and every fixed size goes
/// through <see cref="Px(float)"/>. Controls still use anchors/containers for the layout itself, so
/// only font sizes, paddings and minimum sizes are scaled. Content scaling
/// (<c>display/window/stretch</c>) is <b>not</b> used: it is process-global and would also scale the
/// existing console/editor/vehicle HUD scenes.</para>
///
/// <para>Not a <see cref="Node"/>: <see cref="UiRoot"/> owns one instance, feeds it viewport sizes
/// and rebuilds the <see cref="Theme"/> when <see cref="Changed"/> fires.</para>
/// </summary>
public sealed class UiMetrics {
    /// <summary>Design height in pixels; width is implied by the viewport aspect ratio.</summary>
    public const float DesignHeight = 1080f;

    /// <summary>Lower clamp (4:3 / small windows).</summary>
    public const float MinScale = 0.75f;

    /// <summary>Upper clamp (4K).</summary>
    public const float MaxScale = 2.0f;

    /// <summary>Minimum physical touch target (9.5 mm, the Android/Material comfortable minimum).</summary>
    public const float MinTouchMillimeters = 9.5f;

    // Refined Transit Cockpit typography scale @ 1920×1080 (still crisp at 0.75× 720p):
    // Hero 40 · Heading 28 · Title 20 · Body 17 · Small/Caption 14 · Micro 12.
    public const int HeroDesignSize = 40;
    public const int HeadingDesignSize = 28;
    public const int TitleDesignSize = 20;
    public const int BodyDesignSize = 17;
    public const int SmallDesignSize = 14;
    public const int MicroDesignSize = 12;

    float _scale = 1f;
    Vector2 _viewportSize = new(1920f, 1080f);
    float _safeLeft;
    float _safeTop;
    float _safeRight;
    float _safeBottom;
    bool _hasSafeArea;

    /// <summary>Current UI scale factor (0.75 … 2.0).</summary>
    public float Scale => _scale;

    /// <summary>Last viewport size passed to <see cref="Update"/> (design-independent, real pixels).</summary>
    public Vector2 ViewportSize => _viewportSize;

    /// <summary>Left safe-area inset in real pixels (notch / rounded corner / system gesture area).</summary>
    public float SafeMarginLeft => _safeLeft;

    /// <summary>Top safe-area inset in real pixels.</summary>
    public float SafeMarginTop => _safeTop;

    /// <summary>Right safe-area inset in real pixels.</summary>
    public float SafeMarginRight => _safeRight;

    /// <summary>Bottom safe-area inset in real pixels (home indicator / gesture bar).</summary>
    public float SafeMarginBottom => _safeBottom;

    /// <summary>True when the display reported a usable safe area (desktop/headless reports none).</summary>
    public bool HasSafeArea => _hasSafeArea;

    /// <summary>Usable viewport rectangle after removing the display safe-area insets.</summary>
    public Rect2 SafeRect {
        get {
            float width = Mathf.Max(0f, _viewportSize.X - _safeLeft - _safeRight);
            float height = Mathf.Max(0f, _viewportSize.Y - _safeTop - _safeBottom);
            return new Rect2(_safeLeft, _safeTop, width, height);
        }
    }

    /// <summary>Device DPI as reported by the display server (96 when unavailable).</summary>
    public float PhysicalDpi {
        get {
            try {
                int dpi = DisplayServer.ScreenGetDpi();
                return dpi > 24 ? dpi : 96f;
            } catch (Exception) {
                return 96f;
            }
        }
    }

    /// <summary>Raised whenever <see cref="Scale"/> or <see cref="ViewportSize"/> actually changed.</summary>
    public event Action? Changed;

    // Scaled integer font sizes (with readable floor for 720p CJK legibility).
    public int HeroFontSize => Mathf.Max(26, Px(HeroDesignSize));
    public int HeadingFontSize => Mathf.Max(20, Px(HeadingDesignSize));
    public int TitleFontSize => Mathf.Max(15, Px(TitleDesignSize));
    public int BodyFontSize => Mathf.Max(13, Px(BodyDesignSize));
    public int SmallFontSize => Mathf.Max(11, Px(SmallDesignSize));
    public int MicroFontSize => Mathf.Max(10, Px(MicroDesignSize));

    /// <summary>
    /// Recomputes <see cref="Scale"/> from the viewport size. Safe to call every frame: raises
    /// <see cref="Changed"/> only when the rounded scale or the viewport size changed.
    /// </summary>
    public void Update(Vector2 viewportSize) {
        float height = viewportSize.Y;
        bool valid = float.IsFinite(height) && height > 0f && float.IsFinite(viewportSize.X) &&
                     viewportSize.X > 0f;
        if (!valid) {
            viewportSize = new Vector2(1920f, 1080f);
            height = DesignHeight;
        }

        float scale = Mathf.Clamp(height / DesignHeight, MinScale, MaxScale);
        bool sizeChanged = !_viewportSize.IsEqualApprox(viewportSize);
        bool scaleChanged = Math.Abs(scale - _scale) > 0.0001f;
        _viewportSize = viewportSize;
        bool safeChanged = RefreshSafeArea();
        if (!sizeChanged && !scaleChanged && !safeChanged) {
            return;
        }
        _scale = scale;
        Changed?.Invoke();
    }

    /// <summary>
    /// Reads <see cref="DisplayServer.GetDisplaySafeArea"/> and converts it to per-edge insets against
    /// the current viewport. Returns true when the insets changed. Desktop/headless servers report an
    /// empty or full rectangle, which resolves to zero insets.
    /// </summary>
    bool RefreshSafeArea() {
        float left = 0f;
        float top = 0f;
        float right = 0f;
        float bottom = 0f;
        try {
            Rect2I area = DisplayServer.GetDisplaySafeArea();
            if (area.Size.X > 0 && area.Size.Y > 0 &&
                (area.Position.X > 0 || area.Position.Y > 0 ||
                 area.Size.X < _viewportSize.X || area.Size.Y < _viewportSize.Y)) {
                // The safe area is reported in screen pixels. The game window is full-screen on the
                // devices that report one, so the insets can be applied directly. Clamp defensively:
                // a bogus rectangle must never collapse the usable area.
                left = Mathf.Clamp(area.Position.X, 0f, _viewportSize.X * 0.25f);
                top = Mathf.Clamp(area.Position.Y, 0f, _viewportSize.Y * 0.25f);
                right = Mathf.Clamp(_viewportSize.X - (area.Position.X + area.Size.X), 0f,
                    _viewportSize.X * 0.25f);
                bottom = Mathf.Clamp(_viewportSize.Y - (area.Position.Y + area.Size.Y), 0f,
                    _viewportSize.Y * 0.25f);
            }
        } catch (Exception) {
            // Display server unavailable (headless): keep zero insets.
        }

        bool reported = left > 0.5f || top > 0.5f || right > 0.5f || bottom > 0.5f;
        bool changed = Math.Abs(left - _safeLeft) > 0.5f || Math.Abs(top - _safeTop) > 0.5f ||
                       Math.Abs(right - _safeRight) > 0.5f || Math.Abs(bottom - _safeBottom) > 0.5f ||
                       reported != _hasSafeArea;
        _safeLeft = left;
        _safeTop = top;
        _safeRight = right;
        _safeBottom = bottom;
        _hasSafeArea = reported;
        return changed;
    }

    /// <summary>Design pixels → integer screen pixels at the current scale.</summary>
    public int Px(float designPx) => Mathf.RoundToInt(designPx * _scale);

    /// <summary>Design pixels → fractional screen pixels (only for sizes/positions that tolerate it).</summary>
    public float PxFloat(float designPx) => designPx * _scale;

    /// <summary>Design pixel size scaled as a <see cref="Vector2"/>.</summary>
    public Vector2 PxSize(float designWidth, float designHeight) =>
        new(PxFloat(designWidth), PxFloat(designHeight));

    /// <summary>
    /// Touch target size in real pixels: the normally scaled size, but never below the physical
    /// <see cref="MinTouchMillimeters"/> target converted through the device DPI. A 400+ DPI phone at
    /// 720p would otherwise produce physically tiny buttons.
    /// </summary>
    public float TouchPx(float designPx) {
        float physicalMinimum = PhysicalDpi / 25.4f * MinTouchMillimeters;
        return Mathf.Max(PxFloat(designPx), physicalMinimum);
    }

    /// <summary>Same as <see cref="TouchPx"/> for rounded integer sizes.</summary>
    public int TouchPxInt(float designPx) => Mathf.RoundToInt(TouchPx(designPx));
}
