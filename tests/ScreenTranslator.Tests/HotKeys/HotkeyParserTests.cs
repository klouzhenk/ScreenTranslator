using ScreenTranslator.HotKeys;
using System.Windows.Input;

namespace ScreenTranslator.Tests.HotKeys;

public class HotkeyParserTests
{
    [Fact]
    public void Parse_Valid_CtrlAltT()
    {
        // Arrange && Act
        var (modifers, vk) = HotkeyParser.Parse("Ctrl+Alt+T");

        // Assert
        Assert.Equal(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, modifers);
        Assert.Equal((uint)KeyInterop.VirtualKeyFromKey(Key.T), vk);
    }

    [Theory]
    [InlineData("Ctrl+Alt+T")]
    [InlineData("ctrl+alt+t")]
    [InlineData("CTRL+ALT+T")]
    [InlineData(" Ctrl + Alt + T ")]
    [InlineData("Control+Alt+T")]
    public void Parse_ValidInputVariations_ReturnsSameModifiersAndKey(string input)
    {
        // Arrange && Act
        var (modifiers, vk) = HotkeyParser.Parse(input);

        // Assert
        Assert.Equal(NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT, modifiers);
        Assert.Equal((uint)KeyInterop.VirtualKeyFromKey(Key.T), vk);
    }

    [Fact]
    public void Parse_EmptyInput_ThrowsArgumentException()
    {
        // Arrange && Act && Assert
        Assert.Throws<ArgumentException>(() => HotkeyParser.Parse(""));
    }

    [Fact]
    public void Parse_OnlyKeyWithoutModifier_ThrowsFormatException()
    {
        // Arrange && Act && Assert
        Assert.Throws<FormatException>(() => HotkeyParser.Parse("T"));
    }

    [Fact]
    public void Parse_UnknownModifier_ThrowsFormatException()
    {
        // Arrange && Act && Assert
        Assert.Throws<FormatException>(() => HotkeyParser.Parse("Meta+T"));
    }

    [Fact]
    public void Parse_UnknownKey_ThrowsFormatException()
    {
        // Arrange && Act && Assert
        Assert.Throws<FormatException>(() => HotkeyParser.Parse("Ctrl+Alt+Blabla"));
    }
}
