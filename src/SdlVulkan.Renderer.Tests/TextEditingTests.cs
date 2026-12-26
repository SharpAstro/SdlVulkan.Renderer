using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DIR.Lib;
using Shouldly;
using Xunit;

namespace SdlVulkan.Renderer.Tests;

/// <summary>
/// What a view does with SDL's TEXT_EDITING event (<see cref="SdlWindowView.TextEdited"/>), with no window: an app that gave the view
/// its <see cref="SdlWindowView.Ui"/> gets the composition into its field with no handler of its own.
/// </summary>
public class TextEditingTests
{
    private static SdlWindowView NewView()
        => new((SdlVulkanWindow)RuntimeHelpers.GetUninitializedObject(typeof(SdlVulkanWindow)),
            (VkRenderer)RuntimeHelpers.GetUninitializedObject(typeof(VkRenderer)))
        {
            NeedsRedraw = false,
        };

    private static (WindowUiSettings Ui, TextInputState Field) Focused()
    {
        var ui = new WindowUiSettings();
        var field = new TextInputState();
        ui.Focus.Focus(field);
        return (ui, field);
    }

    [Fact]
    public void TheFieldWithTheKeyboardShowsTheCompositionAndAFrameIsOwed()
    {
        var (ui, field) = Focused();
        var view = NewView();
        view.Ui = ui;

        view.TextEdited("ni'hao", 6, 0);

        field.Composition.ShouldBe("ni'hao");
        view.NeedsRedraw.ShouldBeTrue();
    }

    [Fact]
    public void TheFrameForACompositionIsAWholeOne()
    {
        // Longer text can wrap or scroll the field, so its caret's rectangle alone would leave the old text standing.
        var (ui, _) = Focused();
        var view = NewView();
        view.Ui = ui;

        view.TextEdited("ni", 2, 0);

        view.RedrawPendingForCaret.ShouldBeFalse();
        view.RedrawPendingForCheckPointerMovesAndCaretAlone.ShouldBeFalse();
    }

    [Fact]
    public void AHandlerFindsTheFieldComposingAlready()
    {
        var (ui, field) = Focused();
        var view = NewView();
        view.Ui = ui;
        var seen = new List<string>();
        view.OnTextEditing = (text, start, length) => seen.Add($"{text} {start} {length}, field: {field.Composition}");

        view.TextEdited("ni", 2, 0);
        view.TextEdited("", 0, 0);

        seen.ShouldBe(["ni 2 0, field: ni", " 0 0, field: "]);
    }

    [Fact]
    public void AnAppWithAHandlerAloneIsToldWhatSdlSaid()
    {
        var view = NewView();
        var seen = new List<(string, int, int)>();
        view.OnTextEditing = (text, start, length) => seen.Add((text, start, length));

        view.TextEdited("nihao", -1, -1);

        seen.ShouldBe([("nihao", -1, -1)]);
        view.NeedsRedraw.ShouldBeTrue();
    }

    [Fact]
    public void AWindowThatTakesNoCompositionOwesNoFrame()
    {
        var view = NewView();

        view.TextEdited("ni", 2, 0);

        view.NeedsRedraw.ShouldBeFalse();
    }
}
