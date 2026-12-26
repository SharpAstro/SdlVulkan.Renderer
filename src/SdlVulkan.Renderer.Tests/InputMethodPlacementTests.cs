using DIR.Lib;
using Shouldly;
using Xunit;
using Area = SdlVulkan.Renderer.InputMethodPlacement.Area;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// An input method's composition in a window's text fields, and what the platform is told of it: no SDL, no window, no input method.
/// The caret is set as a paint of the field sets it.
/// </summary>
public class InputMethodPlacementTests
{
    private readonly InputMethodPlacement _placement = new();
    private readonly WindowUiSettings _ui = new();
    private readonly TextInputState _field = new();

    public InputMethodPlacementTests() => _ui.Focus.Focus(_field);

    // A caret painted at x, 2 px wide and 20 high.
    private static RectInt CaretAt(int x, int y = 100) => new(new PointInt(x + 2, y + 20), new PointInt(x, y));

    private InputMethodPlacement.Told FrameWithCaretAt(int x, int y = 100, float density = 1f)
    {
        _ui.CaretRect = CaretAt(x, y);
        return _placement.AfterFrame(_ui, density);
    }

    [Fact]
    public void TheFieldWithTheKeyboardShowsTheCompositionAndItsTextIsLeftAlone()
    {
        _field.InsertText("say ");

        _placement.Edited(_ui, "ni'hao", 6, 0);

        _field.Composition.ShouldBe("ni'hao");
        _field.CompositionCursor.ShouldBe(6);
        _field.Text.ShouldBe("say ");
    }

    [Fact]
    public void AnEmptyCompositionEndsIt()
    {
        _placement.Edited(_ui, "ni", 2, 0);

        _placement.Edited(_ui, "", 0, 0);

        _field.IsComposing.ShouldBeFalse();
    }

    [Fact]
    public void ACaretTheInputMethodDidNotSayIsAfterWhatIsTyped()
    {
        // SDL's -1 for both (Wayland, an input method that hides its caret).
        _placement.Edited(_ui, "nihao", -1, -1);

        _field.CompositionCursor.ShouldBe(5);
        _field.CompositionLength.ShouldBe(0);
    }

    [Fact]
    public void ACompositionWithNoFieldToTakeItIsDropped()
    {
        _ui.Focus.Blur();

        _placement.Edited(_ui, "ni", 2, 0);
        _placement.Edited(null, "ni", 2, 0);

        _field.IsComposing.ShouldBeFalse();
        _placement.AfterFrame(_ui, 1f).ShouldBe(new InputMethodPlacement.Told(null, EndComposition: false));
    }

    [Fact]
    public void ThePlaceIsTheCaretsAndIsSaidOnceUntilItMoves()
    {
        FrameWithCaretAt(40).Place.ShouldBe(new Area(40, 100, 2, 20));
        FrameWithCaretAt(40).Place.ShouldBeNull();
        FrameWithCaretAt(55).Place.ShouldBe(new Area(55, 100, 2, 20));
    }

    [Fact]
    public void ThePlaceStaysWhereTheCompositionBeganWhileItIsTyped()
    {
        FrameWithCaretAt(40);

        // Each letter moves the caret on; the candidates do not run along with it.
        _placement.Edited(_ui, "n", 1, 0);
        FrameWithCaretAt(50).Place.ShouldBeNull();
        _placement.Edited(_ui, "ni", 2, 0);
        FrameWithCaretAt(58).Place.ShouldBeNull();

        // Committed: what comes next is typed after it.
        _placement.Edited(_ui, "", 0, 0);
        _field.InsertText("你");
        FrameWithCaretAt(64).Place.ShouldBe(new Area(64, 100, 2, 20));
    }

    [Fact]
    public void ACompositionThatFollowsACommitWithNoFrameBetweenBeginsAtItsOwnPlace()
    {
        FrameWithCaretAt(40);
        _placement.Edited(_ui, "han", 3, 0);
        FrameWithCaretAt(58).Place.ShouldBeNull();

        // One message of the input method's carries the result and the next composition (Korean, each syllable): the loop takes
        // both before it draws.
        _placement.Edited(_ui, "", 0, 0);
        _field.InsertText("한");
        _placement.Edited(_ui, "na", 2, 0);

        FrameWithCaretAt(90).Place.ShouldBe(new Area(90, 100, 2, 20));
        _placement.Edited(_ui, "nan", 3, 0);
        FrameWithCaretAt(98).Place.ShouldBeNull();
    }

    [Fact]
    public void ThePlaceGoesToTheClauseBeingConvertedAndBackWhenThereIsNone()
    {
        FrameWithCaretAt(40);
        _placement.Edited(_ui, "わたしはがくせい", 8, 0);
        FrameWithCaretAt(200).Place.ShouldBeNull();

        // The second clause: the input method has its caret at that clause's start.
        _placement.Edited(_ui, "私は学生", 2, 2);
        FrameWithCaretAt(80).Place.ShouldBe(new Area(80, 100, 2, 20));

        // Back to plain typing (Escape): where the composition began.
        _placement.Edited(_ui, "わたしはがくせい", 8, 0);
        FrameWithCaretAt(200).Place.ShouldBe(new Area(40, 100, 2, 20));
    }

    [Fact]
    public void ACompositionBegunBeforeTheFieldWasEverPaintedStaysAtItsFirstPlace()
    {
        _placement.Edited(_ui, "n", 1, 0);
        FrameWithCaretAt(50).Place.ShouldBe(new Area(50, 100, 2, 20));

        _placement.Edited(_ui, "ni", 2, 0);
        FrameWithCaretAt(58).Place.ShouldBeNull();
    }

    [Fact]
    public void ThePlaceIsInWindowCoordinates()
    {
        // A Retina iPad: two pixels a point. Never empty, however thin the caret.
        FrameWithCaretAt(41, 100, density: 2f).Place.ShouldBe(new Area(20, 50, 1, 10));
        FrameWithCaretAt(60, 90, density: 3f).Place.ShouldBe(new Area(20, 30, 1, 7));
    }

    [Fact]
    public void ACaretThatWasNotPaintedChangesNothing()
    {
        FrameWithCaretAt(40);

        // Scrolled out of its box by the wheel: the renderers report no caret.
        _ui.CaretRect = default;

        _placement.AfterFrame(_ui, 1f).ShouldBe(new InputMethodPlacement.Told(null, EndComposition: false));
    }

    [Fact]
    public void ACompositionEndsOnceWhenAnotherFieldTakesTheKeyboard()
    {
        FrameWithCaretAt(40);
        _placement.Edited(_ui, "ni", 2, 0);
        FrameWithCaretAt(58).EndComposition.ShouldBeFalse();

        // Without it the next key would type all of "nih" into the other field.
        var other = new TextInputState();
        _ui.Focus.Focus(other);

        var told = FrameWithCaretAt(300, 20);
        told.EndComposition.ShouldBeTrue();
        told.Place.ShouldBe(new Area(300, 20, 2, 20));
        FrameWithCaretAt(300, 20).EndComposition.ShouldBeFalse();
        other.IsComposing.ShouldBeFalse();
    }

    [Fact]
    public void ACompositionEndsWhenNoFieldHasTheKeyboardAnyMore()
    {
        _placement.Edited(_ui, "ni", 2, 0);
        _ui.Focus.Blur();

        _placement.AfterFrame(_ui, 1f).ShouldBe(new InputMethodPlacement.Told(null, EndComposition: true));
        _placement.AfterFrame(_ui, 1f).EndComposition.ShouldBeFalse();
    }

    [Fact]
    public void AFieldThatTakesTheKeyboardBackIsToldOfAgainWhereItWas()
    {
        FrameWithCaretAt(40);
        _ui.Focus.Blur();
        _placement.AfterFrame(_ui, 1f);

        _ui.Focus.Focus(_field);

        FrameWithCaretAt(40).Place.ShouldBe(new Area(40, 100, 2, 20));
    }

    [Fact]
    public void AWindowWithNoSharedSettingsIsToldNothing()
        => _placement.AfterFrame(null, 1f).ShouldBe(new InputMethodPlacement.Told(null, EndComposition: false));
}
