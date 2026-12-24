using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Focusable DALi container replicating NuvioTV's focus ring (2-3px border), smooth 1.02x scale-up,
/// and OK button short-press (Activated) vs long-press >= 600ms (LongPressed).
/// </summary>
public class NuvioFocusableCard : View
{
    private Color _normalBackground;
    private readonly Color _focusedBackground;
    private readonly Color _focusRingColor;
    private readonly float _focusedScale;
    private readonly bool _borderless;
    private readonly bool _enableDepthShadow;
    private readonly Shadow? _restingShadow;
    private readonly Shadow? _focusedShadow;
    private readonly View? _focusFillLayer;
    private Animation? _focusAnim;
    private global::Tizen.NUI.Timer? _longPressTimer;
    private long _pressDownTicks;
    private bool _longPressFired;
    private bool _isFocused;

    public string TagId { get; set; } = string.Empty;
    public event EventHandler? Activated;
    public event EventHandler? LongPressed;

    public NuvioFocusableCard(
        float width,
        float height,
        Color? normalBackground = null,
        Color? focusedBackground = null,
        Color? focusRingColor = null,
        float cornerRadius = NuvioThemeTokens.CardCornerRadius,
        float focusedScale = NuvioThemeTokens.FocusedScale,
        bool borderless = false,
        bool enableDepthShadow = false,
        bool animateBackgroundFill = false)
    {
        _normalBackground = normalBackground ?? NuvioThemeTokens.BackgroundCard;
        _focusedBackground = focusedBackground ?? NuvioThemeTokens.FocusBackground;
        _focusRingColor = focusRingColor ?? NuvioThemeTokens.FocusRing;
        _focusedScale = focusedScale;
        _borderless = borderless;
        _enableDepthShadow = enableDepthShadow;

        Size = new Size(width, height);
        CornerRadius = NuvioThemeTokens.UniformRadius(cornerRadius);
        CornerRadiusPolicy = VisualTransformPolicyType.Absolute;
        BackgroundColor = _normalBackground;
        BorderlineWidth = _borderless ? 0f : 1f;
        BorderlineColor = _borderless ? Color.Transparent : NuvioThemeTokens.Border;
        Focusable = true;
        FocusableInTouch = true;
        PivotPoint = Position.PivotPointCenter;

        if (animateBackgroundFill)
        {
            _focusFillLayer = new View
            {
                Position = new Position(0f, 0f),
                Size = new Size(width, height),
                BackgroundColor = _focusedBackground,
                CornerRadius = NuvioThemeTokens.UniformRadius(cornerRadius),
                CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
                Opacity = 0f
            };
            base.Add(_focusFillLayer);
        }

        if (_enableDepthShadow)
        {
            // GPU-efficient Nuvio TV resting shadow (10px blur) + lifted focused shadow (28px blur) for smooth 60 FPS TV scrolling
            _restingShadow = new Shadow(10f, NuvioThemeTokens.FromHex("#000000", 0.28f), new Vector2(0f, 5f), new Vector2(-1f, -1f));
            _focusedShadow = new Shadow(28f, NuvioThemeTokens.FromHex("#000000", 0.56f), new Vector2(0f, 16f), new Vector2(-3f, -1f));
            BoxShadow = _restingShadow;
        }

        FocusGained += OnFocusGained;
        FocusLost += OnFocusLost;
        KeyEvent += OnCardKeyEvent;
    }

    public void TriggerActivated() => Activated?.Invoke(this, EventArgs.Empty);

    public void SetNormalBackground(Color color)
    {
        _normalBackground = color;
        if (!_isFocused || _focusFillLayer is not null)
        {
            BackgroundColor = _normalBackground;
        }
    }

    private void OnFocusGained(object? sender, EventArgs e)
    {
        _isFocused = true;
        if (_focusFillLayer is null)
        {
            BackgroundColor = _focusedBackground;
        }
        if (_borderless)
        {
            BorderlineWidth = 0f;
            BorderlineColor = Color.Transparent;
            if (_enableDepthShadow) RaiseToTop();
        }
        else
        {
            BorderlineWidth = NuvioThemeTokens.FocusedBorderWidth;
            BorderlineColor = _focusRingColor;
        }
        if (_enableDepthShadow && _focusedShadow is not null)
        {
            BoxShadow = _focusedShadow;
        }
        AnimateFocus(_focusedScale, focused: true);
    }

    private void OnFocusLost(object? sender, EventArgs e)
    {
        _isFocused = false;
        CancelLongPressTimer();
        _pressDownTicks = 0;
        _longPressFired = false;
        if (_focusFillLayer is null)
        {
            BackgroundColor = _normalBackground;
        }
        if (_borderless)
        {
            BorderlineWidth = 0f;
            BorderlineColor = Color.Transparent;
        }
        else
        {
            BorderlineWidth = 1f;
            BorderlineColor = NuvioThemeTokens.Border;
        }
        if (_enableDepthShadow)
        {
            BoxShadow = _restingShadow;
        }
        AnimateFocus(1.0f, focused: false);
    }

    private bool OnCardKeyEvent(object source, KeyEventArgs e)
    {
        if (e.Key.KeyPressedName is not ("Return" or "KP_Enter" or "Select"))
        {
            return false;
        }

        if (e.Key.State == Key.StateType.Down)
        {
            if (_pressDownTicks == 0)
            {
                _pressDownTicks = Environment.TickCount64;
                _longPressFired = false;

                // Fire LongPressed WHILE the button is still held down (~500ms) so the context menu appears immediately
                if (LongPressed is not null)
                {
                    StartLongPressTimer();
                }
            }
            return true;
        }

        if (e.Key.State == Key.StateType.Up)
        {
            CancelLongPressTimer();
            if (_longPressFired)
            {
                _pressDownTicks = 0;
                _longPressFired = false;
                return true;
            }
            if (_pressDownTicks == 0)
            {
                return false;
            }

            long heldMs = Environment.TickCount64 - _pressDownTicks;
            _pressDownTicks = 0;

            if (heldMs >= 500 && LongPressed is not null)
            {
                LongPressed?.Invoke(this, EventArgs.Empty);
            }
            else
            {
                Activated?.Invoke(this, EventArgs.Empty);
            }
            return true;
        }

        return false;
    }

    private void StartLongPressTimer()
    {
        CancelLongPressTimer();
        try
        {
            var t = new global::Tizen.NUI.Timer(500u);
            t.Tick += (_, _) =>
            {
                if (ReferenceEquals(_longPressTimer, t)) _longPressTimer = null;
                // Nunca chamar t.Dispose() de dentro do próprio callback Tick (use-after-free no Dali::Timer)
                UiThreadDispatcher.Post(() => { try { t.Dispose(); } catch { } });
                if (_pressDownTicks != 0 && !_longPressFired && _isFocused)
                {
                    _longPressFired = true;
                    LongPressed?.Invoke(this, EventArgs.Empty);
                }
                return false;
            };
            _longPressTimer = t;
            t.Start();
        }
        catch { }
    }

    private void CancelLongPressTimer()
    {
        var t = _longPressTimer;
        _longPressTimer = null;
        if (t is not null)
        {
            try { t.Stop(); t.Dispose(); } catch { }
        }
    }

    protected override void Dispose(DisposeTypes type)
    {
        CancelLongPressTimer();
        base.Dispose(type);
    }

    private void AnimateFocus(float targetScale, bool focused)
    {
        float targetFillOpacity = focused ? 1.0f : 0.0f;
        try
        {
            if (_focusAnim is null)
            {
                _focusAnim = new Animation(220)
                {
                    DefaultAlphaFunction = new AlphaFunction(new Vector2(0.22f, 1.0f), new Vector2(0.36f, 1.0f))
                };
            }
            else
            {
                _focusAnim.Stop();
                _focusAnim.Clear();
            }
            _focusAnim.AnimateTo(this, "Scale", new Vector3(targetScale, targetScale, 1f));
            if (_focusFillLayer is not null)
            {
                _focusAnim.AnimateTo(_focusFillLayer, "Opacity", targetFillOpacity, 0, 200);
            }
            _focusAnim.Play();
        }
        catch
        {
            Scale = new Vector3(targetScale, targetScale, 1f);
            if (_focusFillLayer is not null)
            {
                _focusFillLayer.Opacity = targetFillOpacity;
            }
        }
    }
}
