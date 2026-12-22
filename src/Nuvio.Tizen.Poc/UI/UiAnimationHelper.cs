using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Reusable GPU-accelerated DALi animation helpers for Nuvio TV-style smooth transitions
/// (fade, slide, spring-like ease-out focus scale, and hero crossfade).
/// </summary>
public static class UiAnimationHelper
{
    // Strongly root in-flight DALi animations so .NET GC never collects the managed wrapper before Finished fires.
    private static readonly HashSet<Animation> ActiveAnimations = new();

    private static void TrackAndPlay(Animation anim, Action? onFinished = null)
    {
        ActiveAnimations.Add(anim);
        anim.Finished += (_, _) =>
        {
            ActiveAnimations.Remove(anim);
            try { anim.Dispose(); } catch { }
            try { onFinished?.Invoke(); } catch { }
        };
        anim.Play();
    }

    public static void FadeIn(View view, int durationMs = 220)
    {
        try
        {
            // Start at 0.02f (strictly > 0) so Tizen NUI FocusManager never rejects focus targets inside a fading-in container
            view.Opacity = 0.02f;
            view.Show();
            var anim = new Animation(durationMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(view, "Opacity", 1.0f);
            TrackAndPlay(anim);
        }
        catch
        {
            view.Opacity = 1.0f;
            view.Show();
        }
    }

    public static void FadeOutAndHide(View view, int durationMs = 180, Action? onFinished = null)
    {
        if (!view.Visibility)
        {
            onFinished?.Invoke();
            return;
        }
        try
        {
            var anim = new Animation(durationMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOut)
            };
            anim.AnimateTo(view, "Opacity", 0.0f);
            TrackAndPlay(anim, () =>
            {
                view.Hide();
                view.Opacity = 1.0f;
                onFinished?.Invoke();
            });
        }
        catch
        {
            view.Hide();
            view.Opacity = 1.0f;
            onFinished?.Invoke();
        }
    }

    public static void SlideX(View view, float fromX, float toX, int durationMs = 220, Action? onFinished = null)
    {
        try
        {
            view.PositionX = fromX;
            var anim = new Animation(durationMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(view, "PositionX", toX);
            TrackAndPlay(anim, onFinished);
        }
        catch
        {
            view.PositionX = toX;
            onFinished?.Invoke();
        }
    }

    public static void PulseCrossfade(View view, int durationMs = 260)
    {
        try
        {
            view.Opacity = 0.25f;
            var anim = new Animation(durationMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(view, "Opacity", 1.0f);
            TrackAndPlay(anim);
        }
        catch
        {
            view.Opacity = 1.0f;
        }
    }

    public static void ScaleFadeIn(View view, int durationMs = 220)
    {
        try
        {
            view.Opacity = 0.02f;
            view.Scale = new Vector3(0.95f, 0.95f, 1f);
            view.Show();
            var anim = new Animation(durationMs)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(view, "Opacity", 1.0f);
            anim.AnimateTo(view, "Scale", new Vector3(1f, 1f, 1f));
            TrackAndPlay(anim);
        }
        catch
        {
            view.Opacity = 1.0f;
            view.Scale = new Vector3(1f, 1f, 1f);
            view.Show();
        }
    }

    /// <summary>
    /// Applies Tizen DALi GPU BackgroundBlurEffect via reflection so the same binary runs cleanly
    /// on both Tizen 9 (API 12, returns RenderEffect) and Tizen 10+ (API 13/14, returns BackgroundBlurEffect)
    /// without triggering JIT MissingMethodException.
    /// Returns true when the native GPU RenderEffect was applied.
    /// </summary>
    public static bool TryApplyBackgroundBlur(View target, float radius = 32f)
    {
        return TryApplyNamedRenderEffect(target, "CreateBackgroundBlurEffect", radius);
    }

    /// <summary>
    /// Applies GPU GaussianBlurEffect on Tizen 10+ (for ambient blurred backdrop surfaces) with safe no-op fallback on Tizen 9.
    /// Returns true when the native GPU RenderEffect was applied.
    /// </summary>
    public static bool TryApplyGaussianBlur(View target, float radius = 42f)
    {
        return TryApplyNamedRenderEffect(target, "CreateGaussianBlurEffect", radius);
    }

    private static bool TryApplyNamedRenderEffect(View target, string methodName, float radius)
    {
        try
        {
            var renderEffectType = typeof(RenderEffect);
            var createFloat = renderEffectType.GetMethod(
                methodName,
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                binder: null,
                types: new[] { typeof(float) },
                modifiers: null);

            object? effectObj = createFloat?.Invoke(null, new object[] { radius });
            if (effectObj is null)
            {
                var createUint = renderEffectType.GetMethod(
                    methodName,
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static,
                    binder: null,
                    types: new[] { typeof(uint) },
                    modifiers: null);
                effectObj = createUint?.Invoke(null, new object[] { (uint)Math.Max(1, Math.Round(radius)) });
            }

            if (effectObj is RenderEffect effect)
            {
                target.SetRenderEffect(effect);
                return true;
            }
        }
        catch
        {
            // Translucent frosted glass fallback when GPU blur is unavailable.
        }
        return false;
    }
}
