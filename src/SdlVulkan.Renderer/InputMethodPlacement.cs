using System;
using DIR.Lib;

namespace SdlVulkan.Renderer;

/// <summary>
/// One window's share of an input method (Pinyin, Kana, Hangul and the like): the composition goes into the field that has the
/// keyboard, and after each frame the platform is told where to put the input method's own window, the list of candidates, and
/// that a composition is over when its field has lost the keyboard (which SDL acts on only on Windows,
/// <see cref="SdlVulkanWindow.ClearComposition"/>). No SDL in here: the view asks, and makes the calls.
/// </summary>
/// <remarks>
/// <para>The place is the caret as it was painted (<see cref="WindowUiSettings.CaretRect"/>), in window coordinates. While a
/// composition is typed it stays where the composition began: the caret is at the end of what is typed and moves with every key,
/// and the candidates would run along with it. An input method that converts one clause of several (Japanese) names that clause
/// (<see cref="TextInputState.CompositionLength"/> above 0) and has its caret at the clause's start, so the candidates go there,
/// under the clause they are for.</para>
/// </remarks>
internal sealed class InputMethodPlacement
{
    /// <summary>A rectangle in window coordinates.</summary>
    internal readonly record struct Area(int X, int Y, int Width, int Height);

    /// <summary>What the platform is to be told after a frame.</summary>
    /// <param name="Place">Where the text is typed, or null when what it was told before stands.</param>
    /// <param name="EndComposition">Whether to drop the composition: the field it was typed into no longer has the keyboard.</param>
    internal readonly record struct Told(Area? Place, bool EndComposition);

    // The field the composition in progress is typed into, or null with none.
    private TextInputState? _composing;
    // The field with the keyboard at the last frame, where its caret stood before a composition began, and what the platform was told last.
    private TextInputState? _field;
    private Area? _began;
    private Area? _told;

    /// <summary>
    /// The composition changed: the field with the keyboard shows it. <paramref name="start"/> is its caret and
    /// <paramref name="length"/> the clause being converted, both as SDL gives them: -1 where the input method said none, and the
    /// caret is then after what is typed. An empty <paramref name="text"/> ends the composition.
    /// </summary>
    internal void Edited(WindowUiSettings? ui, string text, int start, int length)
    {
        var field = ui?.Focus.Current;
        field?.SetComposition(text, start < 0 ? text.Length : start, length);
        _composing = text.Length > 0 ? field : null;
        // Over: the next composition begins where the caret is then. A commit and the next composition can arrive with no frame
        // between them (each Korean syllable), so a frame cannot be left to see that there was none.
        if (text.Length == 0)
        {
            _began = null;
        }
    }

    /// <summary>What to tell the platform after a frame was drawn. <paramref name="pixelDensity"/> is the window's pixels per window coordinate.</summary>
    internal Told AfterFrame(WindowUiSettings? ui, float pixelDensity)
    {
        var field = ui?.Focus.Current;

        // Focus went elsewhere with a composition in progress. The input method knows nothing of the app's fields and would carry on
        // with it, so the next key would type the whole of it into the field that has the keyboard now.
        var endComposition = _composing is not null && !ReferenceEquals(_composing, field);
        if (endComposition)
        {
            _composing = null;
        }

        if (ui is null || field is null)
        {
            // The next field is told of wherever it is, at this place too.
            (_field, _began, _told) = (null, null, null);
            return new Told(null, endComposition);
        }
        if (!ReferenceEquals(field, _field))
        {
            (_field, _began) = (field, null);
        }

        // No caret was painted: it is scrolled out of its box, or there is no font. What was said last stands.
        if (ui.CaretRect is not { Width: > 0, Height: > 0 } caret)
        {
            return new Told(null, endComposition);
        }

        var place = InWindowCoordinates(caret, pixelDensity);
        if (!field.IsComposing)
        {
            _began = place;
        }
        else if (field.CompositionLength == 0)
        {
            place = _began ??= place;
        }

        if (place == _told)
        {
            return new Told(null, endComposition);
        }
        _told = place;
        return new Told(place, endComposition);
    }

    private static Area InWindowCoordinates(in RectInt pixels, float density)
    {
        var d = density > 0f ? density : 1f;
        return new Area(
            (int)MathF.Round(pixels.UpperLeft.X / d), (int)MathF.Round(pixels.UpperLeft.Y / d),
            Math.Max(1, (int)MathF.Round(pixels.Width / d)), Math.Max(1, (int)MathF.Round(pixels.Height / d)));
    }
}
