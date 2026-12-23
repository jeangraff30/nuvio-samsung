using Nuvio.Tizen.Core.Utils;
using Xunit;

namespace Nuvio.Tizen.Core.Tests;

public sealed class RowScrollWindowMathTests
{
    private const float ViewportW = 1920f;
    private const float CardW = 264f;
    private const float Gap = 32f;
    private const float PadLeft = 86f;

    [Fact]
    public void WindowedScroll_DoesNotMoveForFirstFiveCards_ThenSlidesAtSixthWithLeftAndRightPeek()
    {
        const int totalItems = 11; // 10 posters + Ver Todos
        float scroll = 0f;

        // Cards 1..5 (indices 0..4): row stays completely still (scroll == 0)
        for (int idx = 0; idx <= 4; idx++)
        {
            scroll = RowScrollWindowMath.ComputeWindowedScrollOffset(idx, totalItems, scroll, ViewportW, CardW, Gap, PadLeft);
            Assert.Equal(0f, scroll);
        }

        // Card 6 (index 5): row slides smoothly so card 1 peeks on the left and card 8 peeks on the right!
        scroll = RowScrollWindowMath.ComputeWindowedScrollOffset(5, totalItems, scroll, ViewportW, CardW, Gap, PadLeft);
        Assert.True(scroll > 250f && scroll < 320f);

        // Verify left peek (card 0 partially visible on left edge)
        float card0Right = PadLeft + CardW - scroll;
        Assert.True(card0Right > 30f && card0Right < 90f);

        // Verify right peek (card 7 partially visible on right edge)
        float step = CardW + Gap;
        float card7Left = PadLeft + 7 * step - scroll;
        Assert.True(card7Left > ViewportW - 90f && card7Left < ViewportW);

        // Going back left to card 5 (index 4) & card 4 (index 3) stays stationary inside visible window
        float scrollAfterBack1 = RowScrollWindowMath.ComputeWindowedScrollOffset(4, totalItems, scroll, ViewportW, CardW, Gap, PadLeft);
        Assert.Equal(scroll, scrollAfterBack1);

        // Returning to card 1 (index 0) snaps cleanly back to 0
        float scrollBackStart = RowScrollWindowMath.ComputeWindowedScrollOffset(0, totalItems, scroll, ViewportW, CardW, Gap, PadLeft);
        Assert.Equal(0f, scrollBackStart);
    }

    [Fact]
    public void VisibleCardRange_ExcludesOffscreenCardsAndPartialGrayEdgeWhenMinVisibleSet()
    {
        // At scroll=0: cards 0..5 are fully visible (264px); card 6 only peeks ~58px on right edge
        var (firstFull, lastFull) = RowScrollWindowMath.ComputeVisibleCardRange(0f, 11, ViewportW, CardW, Gap, PadLeft, minVisiblePx: 100f);
        Assert.Equal(0, firstFull);
        Assert.Equal(5, lastFull);

        // Including peeking cards (minVisiblePx=1): card 6 is included, cards 7..10 stay unloaded
        var (firstAny, lastAny) = RowScrollWindowMath.ComputeVisibleCardRange(0f, 11, ViewportW, CardW, Gap, PadLeft, minVisiblePx: 1f);
        Assert.Equal(0, firstAny);
        Assert.Equal(6, lastAny);
    }

    [Fact]
    public void IsFocusedCardUnderHeader_TrueWhenCardSitsBelowTitle_FalsePastTitle()
    {
        float shortHeaderW = 210f; // e.g. "Em Alta"
        Assert.True(RowScrollWindowMath.IsFocusedCardUnderHeader(0, 0f, PadLeft, CardW, Gap, 1.09f, shortHeaderW));
        Assert.False(RowScrollWindowMath.IsFocusedCardUnderHeader(1, 0f, PadLeft, CardW, Gap, 1.09f, shortHeaderW));

        float wideHeaderW = 420f; // e.g. "Top 10 filmes no Nuvio TV"
        Assert.True(RowScrollWindowMath.IsFocusedCardUnderHeader(0, 0f, PadLeft, CardW, Gap, 1.09f, wideHeaderW));
        Assert.True(RowScrollWindowMath.IsFocusedCardUnderHeader(1, 0f, PadLeft, CardW, Gap, 1.09f, wideHeaderW));
        Assert.False(RowScrollWindowMath.IsFocusedCardUnderHeader(2, 0f, PadLeft, CardW, Gap, 1.09f, wideHeaderW));
    }
}
