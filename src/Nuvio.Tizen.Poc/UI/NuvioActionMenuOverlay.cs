using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) Floating Context Action Menu:
/// - Triggered by holding OK (>= 600ms) on a Season pill or Episode card in Series DetailView
/// - Uses the exact same frosted glass capsule, GPU BackgroundBlurEffect, depth BoxShadow,
///   monochrome SVG icons, pure-WHITE focused pills, scale-up animation, and strict focus trapping
///   as the Nuvio TV Sidebar.
/// </summary>
public sealed class NuvioActionMenuOverlay : View
{
    public sealed record MenuAction(string Label, string IconFile, Action OnSelected, bool IsDestructive = false);

    private readonly View _scrim;
    private readonly View _card;
    private readonly TextLabel _eyebrowLabel;
    private readonly TextLabel _titleLabel;
    private readonly View _buttonsHost;
    private readonly List<NuvioFocusableCard> _buttons = new();

    public bool IsOpen => Visibility;
    public event Action? Closed;

    public NuvioActionMenuOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        _scrim = new View
        {
            Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight),
            Position = new Position(0, 0),
            BackgroundColor = new Color(0f, 0f, 0f, 0.14f)
        };
        Add(_scrim);

        _card = new View
        {
            Position = new Position(640, 260),
            Size = new Size(404, 380),
            BackgroundColor = NuvioThemeTokens.FromHex("#23262F", 0.84f),
            CornerRadius = NuvioThemeTokens.UniformRadius(36f),
            CornerRadiusPolicy = VisualTransformPolicyType.Absolute,
            BorderlineWidth = 1.3f,
            BorderlineColor = new Color(1f, 1f, 1f, 0.22f),
            PivotPoint = Position.PivotPointTopLeft
        };
        UiAnimationHelper.TryApplyBackgroundBlur(_card, 40f);
        NuvioUiComponents.ApplyDepthShadow(_card, blurRadius: 42f, opacity: 0.68f, offsetY: 16f, extents: 8f);
        Add(_card);

        _eyebrowLabel = new TextLabel { Size = new Size(0, 0) };
        _eyebrowLabel.Hide();
        _titleLabel = new TextLabel { Size = new Size(0, 0) };
        _titleLabel.Hide();

        _buttonsHost = new View
        {
            Position = new Position(18, 18),
            Size = new Size(368, 340),
            BackgroundColor = Color.Transparent
        };
        _card.Add(_buttonsHost);

        Hide();
    }

    public void Open(string eyebrow, string title, IReadOnlyList<MenuAction> actions)
    {
        if (actions.Count == 0) return;

        var anchor = FocusManager.Instance.GetCurrentFocusView();
        _eyebrowLabel.Text = eyebrow.ToUpperInvariant();
        _titleLabel.Text = title;

        ClearButtons();

        const float menuW = 404f;
        const float itemW = 368f;
        const float itemH = 64f;
        const float gap = 6f;
        float hostH = actions.Count * itemH + Math.Max(0, actions.Count - 1) * gap;
        float totalH = 36f + hostH;
        _card.SizeHeight = totalH;
        _buttonsHost.SizeHeight = hostH;

        float x = (NuvioThemeTokens.ViewportWidth - menuW) / 2f;
        float y = Math.Max(60f, (NuvioThemeTokens.ViewportHeight - totalH) / 2f);
        bool openRight = true;
        if (anchor is not null && anchor.SizeWidth > 10f && anchor.SizeHeight > 10f)
        {
            try
            {
                var pos = anchor.ScreenPosition;
                float rightSpace = NuvioThemeTokens.ViewportWidth - (pos.X + anchor.SizeWidth + 24f);
                if (rightSpace >= menuW + 32f)
                {
                    x = pos.X + anchor.SizeWidth + 22f;
                    openRight = true;
                }
                else
                {
                    x = pos.X - menuW - 22f;
                    openRight = false;
                }
                y = pos.Y;
            }
            catch { }
        }
        x = Math.Clamp(x, 42f, NuvioThemeTokens.ViewportWidth - menuW - 42f);
        y = Math.Clamp(y, 48f, NuvioThemeTokens.ViewportHeight - totalH - 48f);
        _card.Position = new Position(x, y);
        _card.PivotPoint = openRight ? Position.PivotPointTopLeft : Position.PivotPointTopRight;

        for (int i = 0; i < actions.Count; i++)
        {
            var act = actions[i];
            float rowY = i * (itemH + gap);
            bool isTop = i == 0;
            bool isBottom = i == actions.Count - 1;

            var btn = new NuvioFocusableCard(
                width: itemW,
                height: itemH,
                normalBackground: Color.Transparent,
                focusedBackground: Color.White,
                focusRingColor: Color.Transparent,
                cornerRadius: itemH / 2f,
                focusedScale: 1.03f,
                borderless: true)
            {
                Position = new Position(0, rowY)
            };

            var normalTint = act.IsDestructive ? NuvioThemeTokens.Error : Color.White;
            var iconImg = NuvioUiComponents.CreateMonochromeIcon(act.IconFile, 18f, (itemH - 24f) / 2f, 24f, normalTint);
            btn.Add(iconImg);

            var lbl = new TextLabel
            {
                Position = new Position(56, 0),
                Size = new Size(itemW - 74f, itemH),
                Text = act.Label,
                FontFamily = NuvioThemeTokens.PrimaryFontFamily,
                PixelSize = 21f,
                TextColor = normalTint,
                VerticalAlignment = VerticalAlignment.Center,
                MultiLine = true,
                Ellipsis = true
            };
            NuvioUiComponents.ApplyFontWeight(lbl, "medium");
            btn.Add(lbl);

            btn.FocusGained += (_, _) =>
            {
                var fc = act.IsDestructive ? NuvioThemeTokens.Error : NuvioThemeTokens.Primary;
                iconImg.Color = fc;
                lbl.TextColor = fc;
                NuvioUiComponents.ApplyFontWeight(lbl, "semibold");
            };
            btn.FocusLost += (_, _) =>
            {
                iconImg.Color = normalTint;
                lbl.TextColor = normalTint;
                NuvioUiComponents.ApplyFontWeight(lbl, "medium");
            };
            btn.Activated += (_, _) =>
            {
                Close(notifyCaller: true);
                act.OnSelected();
            };
            btn.KeyEvent += (_, e) =>
            {
                if (e.Key.State != Key.StateType.Down) return false;
                var k = e.Key.KeyPressedName;
                if (k is "Left" or "Right") return true;
                if (isTop && k == "Up") return true;
                if (isBottom && k == "Down") return true;
                return false;
            };

            _buttonsHost.Add(btn);
            _buttons.Add(btn);
        }

        for (int i = 0; i < _buttons.Count; i++)
        {
            _buttons[i].UpFocusableView = i > 0 ? _buttons[i - 1] : _buttons[i];
            _buttons[i].DownFocusableView = i + 1 < _buttons.Count ? _buttons[i + 1] : _buttons[i];
            _buttons[i].LeftFocusableView = _buttons[i];
            _buttons[i].RightFocusableView = _buttons[i];
        }

        Show();
        RaiseToTop();
        UiAnimationHelper.FadeIn(_scrim, 150);
        UiAnimationHelper.ScaleFadeIn(_card, 220);
        FocusManager.Instance.SetCurrentFocusView(_buttons[0]);
    }

    public void Close(bool notifyCaller = true)
    {
        if (!Visibility) return;
        foreach (var b in _buttons) b.Focusable = false;
        Hide();
        _scrim.Opacity = 1f;
        _scrim.Show();
        _card.Opacity = 1f;
        _card.Scale = new Vector3(1f, 1f, 1f);
        _card.Show();
        if (notifyCaller) Closed?.Invoke();
    }

    private void ClearButtons()
    {
        _buttons.Clear();
        while (_buttonsHost.ChildCount > 0)
        {
            var c = _buttonsHost.GetChildAt(0);
            _buttonsHost.Remove(c);
            c.Dispose();
        }
    }
}
