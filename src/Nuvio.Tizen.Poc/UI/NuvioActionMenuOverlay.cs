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
    private Animation? _menuAnim;

    public bool IsOpen => Visibility;
    public event Action? Closed;

    public NuvioActionMenuOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        _scrim = NuvioUiComponents.CreateGlassScrim(0.14f);
        Add(_scrim);

        // Exact concentric geometry matching reference photo:
        // inner pill height = 68px (radius 34px) + uniform 12px padding -> outer circular corner radius = 46px!
        _card = NuvioUiComponents.CreateFrostedGlassPanel(
            640f, 260f, 392f, 380f,
            cornerRadius: 46f,
            pivotPoint: Position.PivotPointTopLeft,
            borderWidth: 1.0f);
        Add(_card);

        _eyebrowLabel = new TextLabel { Size = new Size(0, 0) };
        _eyebrowLabel.Hide();
        _titleLabel = new TextLabel { Size = new Size(0, 0) };
        _titleLabel.Hide();

        _buttonsHost = new View
        {
            Position = new Position(12, 12),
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

        const float menuW = 392f;
        const float itemW = 368f;
        const float itemH = 68f;
        const float gap = 6f;
        float hostH = actions.Count * itemH + Math.Max(0, actions.Count - 1) * gap;
        float totalH = 24f + hostH;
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

            var btn = NuvioUiComponents.CreateGlassMenuItem(
                x: 0f,
                y: rowY,
                width: itemW,
                height: itemH,
                label: act.Label,
                iconFile: act.IconFile,
                onActivated: () =>
                {
                    Close(notifyCaller: true);
                    act.OnSelected();
                },
                isDestructive: act.IsDestructive);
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
        PlayOpenAnimation();
        FocusManager.Instance.SetCurrentFocusView(_buttons[0]);
    }

    private void PlayOpenAnimation()
    {
        try
        {
            _menuAnim?.Stop();
            _menuAnim?.Dispose();
            _scrim.Opacity = 0f;
            _card.Opacity = 0f;
            _card.Scale = new Vector3(0.90f, 0.90f, 1f);

            var anim = new Animation(280)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(_scrim, "Opacity", 1f, 0, 220);
            anim.AnimateTo(_card, "Opacity", 1f, 0, 220);
            anim.AnimateTo(_card, "Scale", new Vector3(1f, 1f, 1f), 0, 280);
            _menuAnim = anim;
            anim.Play();
        }
        catch
        {
            _scrim.Opacity = 1f;
            _card.Opacity = 1f;
            _card.Scale = new Vector3(1f, 1f, 1f);
        }
    }

    public void Close(bool notifyCaller = true)
    {
        if (!Visibility) return;
        foreach (var b in _buttons) b.Focusable = false;
        try
        {
            _menuAnim?.Stop();
            _menuAnim?.Dispose();
            var anim = new Animation(150)
            {
                DefaultAlphaFunction = new AlphaFunction(AlphaFunction.BuiltinFunctions.EaseOutSine)
            };
            anim.AnimateTo(_scrim, "Opacity", 0f);
            anim.AnimateTo(_card, "Opacity", 0f);
            anim.AnimateTo(_card, "Scale", new Vector3(0.94f, 0.94f, 1f));
            _menuAnim = anim;
            anim.Finished += (_, _) =>
            {
                Hide();
                _scrim.Opacity = 1f;
                _scrim.Show();
                _card.Opacity = 1f;
                _card.Scale = new Vector3(1f, 1f, 1f);
                _card.Show();
                if (notifyCaller) Closed?.Invoke();
            };
            anim.Play();
        }
        catch
        {
            Hide();
            _scrim.Opacity = 1f;
            _scrim.Show();
            _card.Opacity = 1f;
            _card.Scale = new Vector3(1f, 1f, 1f);
            _card.Show();
            if (notifyCaller) Closed?.Invoke();
        }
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
