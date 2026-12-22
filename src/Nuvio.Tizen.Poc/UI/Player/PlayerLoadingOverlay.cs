using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI.Player;

/// <summary>
/// Minimalist Nuvio TV-style playback loading screen:
/// pure black backdrop (#000000) with a single centered white radial spinner,
/// fading out smoothly once the first video frame renders.
/// </summary>
public sealed class PlayerLoadingOverlay : View
{
    private readonly View _spinnerHost;
    private Animation? _spinAnim;
    private Animation? _fadeAnim;
    private bool _dismissing;

    public PlayerLoadingOverlay(PosterImageCache _)
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Black;

        _spinnerHost = CreateNuvioActivitySpinner(68f);
        _spinnerHost.Position = new Position(
            (NuvioThemeTokens.ViewportWidth - 68f) / 2f,
            (NuvioThemeTokens.ViewportHeight - 68f) / 2f);
        Add(_spinnerHost);

        Hide();
    }

    public static View CreateNuvioActivitySpinner(float size = 68f)
    {
        var host = new View
        {
            Size = new Size(size, size),
            BackgroundColor = Color.Transparent,
            PivotPoint = Position.PivotPointCenter,
            PositionUsesPivotPoint = false
        };

        const int petals = 12;
        float radius = size * 0.34f;
        float petalW = Math.Max(4f, size * 0.082f);
        float petalH = Math.Max(12f, size * 0.25f);
        float center = size / 2f;

        for (int i = 0; i < petals; i++)
        {
            float angleDeg = i * (360f / petals);
            float rad = angleDeg * (MathF.PI / 180f);
            float alpha = 0.22f + 0.78f * ((float)(i + 1) / petals);

            float cx = center + MathF.Sin(rad) * radius;
            float cy = center - MathF.Cos(rad) * radius;

            var petal = new View
            {
                Size = new Size(petalW, petalH),
                Position = new Position(cx - petalW / 2f, cy - petalH / 2f),
                BackgroundColor = new Color(1f, 1f, 1f, alpha),
                CornerRadius = NuvioThemeTokens.UniformRadius(petalW / 2f),
                PivotPoint = Position.PivotPointCenter,
                Orientation = new Rotation(new Radian(rad), PositionAxis.Z)
            };
            host.Add(petal);
        }

        return host;
    }

    public static Animation? StartSpinnerRotation(View spinner)
    {
        try
        {
            var anim = new Animation(950) { Looping = true };
            anim.AnimateBy(spinner, "Orientation", new Rotation(new Radian(MathF.PI * 2f), PositionAxis.Z));
            anim.Play();
            return anim;
        }
        catch
        {
            return null;
        }
    }

    public void ShowForRequest(StreamPlaybackRequest _)
    {
        StopAnimations();
        _dismissing = false;
        Opacity = 1.0f;
        Show();
        RaiseToTop();
        _spinAnim = StartSpinnerRotation(_spinnerHost);
    }

    public void SetStatus(string _)
    {
        // Minimalist Nuvio TV loading keeps pure black + centered spinner without text clutter.
    }

    public void UpdateFromSnapshot(PlayerTelemetrySnapshot snapshot)
    {
        if (!Visibility || _dismissing) return;

        if (snapshot.HasVideoStarted)
        {
            FadeOutAndHide();
        }
    }

    public void HideImmediate()
    {
        StopAnimations();
        _dismissing = false;
        Opacity = 1.0f;
        Hide();
    }

    private void FadeOutAndHide()
    {
        if (_dismissing || !Visibility) return;
        _dismissing = true;
        try
        {
            _fadeAnim?.Stop();
            _fadeAnim?.Dispose();
            _fadeAnim = new Animation(220);
            _fadeAnim.AnimateTo(this, "Opacity", 0.0f);
            _fadeAnim.Finished += (_, _) =>
            {
                StopSpin();
                Hide();
                Opacity = 1.0f;
                _dismissing = false;
            };
            _fadeAnim.Play();
        }
        catch
        {
            HideImmediate();
        }
    }

    private void StopSpin()
    {
        try
        {
            _spinAnim?.Stop();
            _spinAnim?.Dispose();
            _spinAnim = null;
        }
        catch { }
    }

    private void StopAnimations()
    {
        StopSpin();
        try
        {
            _fadeAnim?.Stop();
            _fadeAnim?.Dispose();
            _fadeAnim = null;
        }
        catch { }
    }
}
