using System.Text.Json.Nodes;
using Taskfold.Core;

namespace Taskfold.Core.Tests.Platform;

public class QuickAddShortcutTests
{
    private const ShortcutModifiers C = ShortcutModifiers.Ctrl, A = ShortcutModifiers.Alt, S = ShortcutModifiers.Shift, W = ShortcutModifiers.Win;

    [Fact]
    public void Default_IsCtrlAltSpace()
    {
        Assert.Equal("Ctrl+Alt+Space", QuickAddShortcut.Default.DisplayString);
        Assert.Null(QuickAddShortcut.Default.Problem);
        Assert.Equal(0x20u, QuickAddShortcut.Default.Key);
    }

    [Fact]
    public void Modifier_BitsMatchWin32()
    {
        Assert.Equal(1u, (uint)ShortcutModifiers.Alt);
        Assert.Equal(2u, (uint)ShortcutModifiers.Ctrl);
        Assert.Equal(4u, (uint)ShortcutModifiers.Shift);
        Assert.Equal(8u, (uint)ShortcutModifiers.Win);
    }

    [Theory]
    [InlineData((uint)'A', C | S, "Ctrl+Shift+A")]
    [InlineData((uint)'7', W, "Win+7")]
    [InlineData(0x74u, ShortcutModifiers.None, "F5")]
    [InlineData(0x70u, C | A | S | W, "Ctrl+Alt+Shift+Win+F1")]
    [InlineData(0x0Du, C, "Ctrl+Enter")]
    [InlineData(0xBBu, C | A, "Ctrl+Alt+=")]
    [InlineData(0x61u, C | A, "Ctrl+Alt+Num 1")]
    [InlineData(0x2Eu, C | S, "Ctrl+Shift+Delete")]
    public void DisplayStrings(uint key, ShortcutModifiers mods, string expected) =>
        Assert.Equal(expected, new QuickAddShortcut(key, mods).DisplayString);

    [Fact]
    public void ExtraModifierBitsAreMasked() =>
        Assert.Equal(C, new QuickAddShortcut((uint)'Q', (ShortcutModifiers)0x4002 | 0).Modifiers & C);

    [Theory]
    [InlineData((uint)'A', ShortcutModifiers.None)]
    [InlineData((uint)'A', S)]
    [InlineData(0x20u, S)]
    public void NeedsModifier(uint key, ShortcutModifiers mods) =>
        Assert.Equal(ShortcutProblemKind.NeedsModifier, new QuickAddShortcut(key, mods).Problem?.Kind);

    [Theory]
    [InlineData(0x70u, ShortcutModifiers.None)]
    [InlineData(0x7Bu, ShortcutModifiers.None)]
    [InlineData((uint)'T', C | A)]
    [InlineData(0x20u, C | A)]
    [InlineData((uint)'K', C | S | A)]
    public void ValidChords(uint key, ShortcutModifiers mods) => Assert.True(new QuickAddShortcut(key, mods).IsValid);

    [Theory]
    [InlineData(0x20u, W, "Windows (input language switch)")]
    [InlineData(0x09u, A, "Windows (app switcher)")]
    [InlineData(0x73u, A, "Windows (close window)")]
    [InlineData(0x2Eu, C | A, "Windows (security screen)")]
    [InlineData(0x1Bu, C | S, "Windows (Task Manager)")]
    [InlineData((uint)'L', W, "Windows (lock screen)")]
    [InlineData((uint)'D', W, "Windows (show desktop)")]
    [InlineData(0x20u, A, "Windows (window menu)")]
    [InlineData(0x1Bu, C, "Windows (Start menu)")]
    [InlineData(0x09u, W, "Windows (Task View)")]
    [InlineData(0x2Cu, ShortcutModifiers.None, "Windows (screenshot)")]
    [InlineData((uint)'C', C, "Windows (editing shortcuts)")]
    public void ReservedChordsNameTheirOwner(uint key, ShortcutModifiers mods, string owner)
    {
        var problem = new QuickAddShortcut(key, mods).Problem;
        Assert.Equal(ShortcutProblemKind.Reserved, problem?.Kind);
        Assert.Equal(owner, problem!.Owner);
        Assert.Contains(owner, problem.Message);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x11u)]
    [InlineData(0x5Bu)]
    [InlineData(0xFFu)]
    [InlineData(0xE8u)]
    public void InvalidKeys(uint key) => Assert.Equal(ShortcutProblemKind.InvalidKey, new QuickAddShortcut(key, C).Problem?.Kind);

    [Fact]
    public void Json_RoundTrip()
    {
        var s = new QuickAddShortcut((uint)'J', C | A | S);
        var text = QuickAddShortcutStore.ToJsonString(s);
        Assert.Equal("{\"key\":74,\"modifiers\":7}", text);
        Assert.Equal(s, QuickAddShortcutStore.FromJsonString(text));
        Assert.Equal(QuickAddShortcut.Default, QuickAddShortcutStore.FromJsonString(QuickAddShortcutStore.ToJsonString(QuickAddShortcut.Default)));
    }

    [Fact]
    public void Json_ClearedSurvivesRoundTrip()
    {
        Assert.Equal("{\"cleared\":true}", QuickAddShortcutStore.ToJsonString(null));
        Assert.Null(QuickAddShortcutStore.FromJsonString("{\"cleared\":true}"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"key\":\"x\",\"modifiers\":1}")]
    [InlineData("{\"key\":999,\"modifiers\":1}")]
    [InlineData("{\"key\":0,\"modifiers\":1}")]
    [InlineData("{\"key\":32,\"modifiers\":-1}")]
    [InlineData("{\"key\":32}")]
    [InlineData("{\"cleared\":false}")]
    public void Json_UnreadableFallsBackToDefault(string? json) => Assert.Equal(QuickAddShortcut.Default, QuickAddShortcutStore.FromJsonString(json));

    [Fact]
    public void Json_NodeApi() =>
        Assert.Equal(new QuickAddShortcut(0x70, ShortcutModifiers.None), QuickAddShortcutStore.FromJson(JsonNode.Parse("{\"key\":112,\"modifiers\":0}")));
}
