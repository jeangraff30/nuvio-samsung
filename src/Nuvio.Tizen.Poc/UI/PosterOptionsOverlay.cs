using Nuvio.Tizen.Core.Models;
using Nuvio.Tizen.Poc.Theme;
using Tizen.NUI;
using Tizen.NUI.BaseComponents;

namespace Nuvio.Tizen.Poc.UI;

/// <summary>
/// Nuvio TV (tvOS 18 Liquid Glass) side-anchored long-press context menu for poster and Continue Watching cards.
/// Scales smoothly beside the currently focused card artwork with frosted blur and white focus pills.
/// </summary>
public sealed class PosterOptionsOverlay : View
{
    private const float MenuWidth = 404f;
    private const float ItemWidth = 368f;
    private const float ItemHeight = 64f;
    private const float ItemGap = 6f;
    private const float PadX = 18f;
    private const float PadY = 18f;

    private readonly View _scrim;
    private readonly View _card;
    private readonly View _buttonsHost;
    private readonly List<NuvioFocusableCard> _buttons = new();

    public event Action? Closed;

    public PosterOptionsOverlay()
    {
        Size = new Size(NuvioThemeTokens.ViewportWidth, NuvioThemeTokens.ViewportHeight);
        Position = new Position(0, 0);
        BackgroundColor = Color.Transparent;

        _scrim = NuvioUiComponents.CreateGlassScrim(0.14f);
        Add(_scrim);

        _card = NuvioUiComponents.CreateFrostedGlassPanel(
            460f, 260f, MenuWidth, 380f,
            cornerRadius: NuvioUiComponents.GlassPanelCornerRadius,
            pivotPoint: Position.PivotPointTopLeft);
        Add(_card);

        _buttonsHost = new View
        {
            Position = new Position(PadX, PadY),
            Size = new Size(ItemWidth, 340),
            BackgroundColor = Color.Transparent
        };
        _card.Add(_buttonsHost);

        Hide();
    }

    public void OpenForCatalogItem(
        CatalogItem item,
        bool inLibrary,
        bool isWatched,
        WatchProgressEntry? progressToRemove,
        Action onOpenDetails,
        Action? onDirectStreams,
        Action? onChooseSource,
        Action onToggleLibrary,
        Action onToggleWatched,
        Action? onRemoveContinueWatching)
    {
        var anchor = FocusManager.Instance.GetCurrentFocusView();
        ClearButtons();

        bool isSeries = item.Type.Equals("series", StringComparison.OrdinalIgnoreCase);
        AddOption(isSeries ? "Ir para o programa" : "Ir para detalhes", "ic_player_info.svg", () => { Dismiss(); onOpenDetails(); });

        if (onDirectStreams is not null)
        {
            AddOption("Reproduzir", "ic_nuvio_play.svg", () => { Dismiss(); onDirectStreams(); });
        }

        if (onChooseSource is not null)
        {
            AddOption("Escolher fonte", "ic_player_source.svg", () => { Dismiss(); onChooseSource(); });
        }

        AddOption(
            inLibrary ? "Remover da Biblioteca" : "Adicionar à Biblioteca",
            inLibrary ? "ic_player_close.svg" : "ic_nav_library.svg",
            () => { Dismiss(); onToggleLibrary(); });

        AddOption(
            isWatched ? "Desmarcar como assistido" : "Marcar como assistido",
            "ic_player_check.svg",
            () => { Dismiss(); onToggleWatched(); });

        if (progressToRemove is not null && onRemoveContinueWatching is not null)
        {
            AddOption(
                "Remover de Continue Assistindo",
                "ic_player_close.svg",
                () => { Dismiss(); onRemoveContinueWatching(); },
                isDestructive: true);
        }

        LayoutAndPositionBeside(anchor);
        WireVerticalFocus();

        Show();
        RaiseToTop();
        UiAnimationHelper.FadeIn(_scrim, 150);
        UiAnimationHelper.ScaleFadeIn(_card, 220);

        if (_buttons.Count > 0)
        {
            FocusManager.Instance.SetCurrentFocusView(_buttons[0]);
        }
    }

    public void Dismiss()
    {
        if (!Visibility) return;
        foreach (var b in _buttons) b.Focusable = false;
        Hide();
        _scrim.Opacity = 1f;
        _card.Opacity = 1f;
        _card.Scale = new Vector3(1f, 1f, 1f);
        Closed?.Invoke();
    }

    private void LayoutAndPositionBeside(View? anchor)
    {
        float hostH = _buttons.Count * ItemHeight + Math.Max(0, _buttons.Count - 1) * ItemGap;
        float totalH = PadY * 2f + hostH;
        _buttonsHost.SizeHeight = hostH;
        _card.SizeHeight = totalH;

        float x = (NuvioThemeTokens.ViewportWidth - MenuWidth) / 2f;
        float y = Math.Max(60f, (NuvioThemeTokens.ViewportHeight - totalH) / 2f);
        bool openRight = true;

        if (anchor is not null && anchor.SizeWidth > 10f && anchor.SizeHeight > 10f)
        {
            try
            {
                var pos = anchor.ScreenPosition;
                float rightSpace = NuvioThemeTokens.ViewportWidth - (pos.X + anchor.SizeWidth + 24f);
                if (rightSpace >= MenuWidth + 32f)
                {
                    x = pos.X + anchor.SizeWidth + 22f;
                    openRight = true;
                }
                else
                {
                    x = pos.X - MenuWidth - 22f;
                    openRight = false;
                }
                y = pos.Y;
            }
            catch
            {
                // Fall back to centered position if anchor was detached.
            }
        }

        x = Math.Clamp(x, 42f, NuvioThemeTokens.ViewportWidth - MenuWidth - 42f);
        y = Math.Clamp(y, 48f, NuvioThemeTokens.ViewportHeight - totalH - 48f);

        _card.Position = new Position(x, y);
        _card.PivotPoint = openRight ? Position.PivotPointTopLeft : Position.PivotPointTopRight;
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

    private void AddOption(string label, string iconFile, Action action, bool isDestructive = false)
    {
        int idx = _buttons.Count;
        float y = idx * (ItemHeight + ItemGap);

        var btn = NuvioUiComponents.CreateGlassMenuItem(
            x: 0f,
            y: y,
            width: ItemWidth,
            height: ItemHeight,
            label: label,
            iconFile: iconFile,
            onActivated: action,
            isDestructive: isDestructive);

        _buttons.Add(btn);
        _buttonsHost.Add(btn);
    }

    private void WireVerticalFocus()
    {
        for (int i = 0; i < _buttons.Count; i++)
        {
            bool isTop = i == 0;
            bool isBottom = i == _buttons.Count - 1;
            _buttons[i].UpFocusableView = !isTop ? _buttons[i - 1] : _buttons[i];
            _buttons[i].DownFocusableView = !isBottom ? _buttons[i + 1] : _buttons[i];
            _buttons[i].LeftFocusableView = _buttons[i];
            _buttons[i].RightFocusableView = _buttons[i];
            _buttons[i].KeyEvent += (_, e) =>
            {
                if (e.Key.State != Key.StateType.Down) return false;
                var k = e.Key.KeyPressedName;
                if (k is "Left" or "Right") return true;
                if (isTop && k == "Up") return true;
                if (isBottom && k == "Down") return true;
                return false;
            };
        }
    }
}
