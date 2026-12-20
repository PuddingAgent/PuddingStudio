using System.Runtime.InteropServices;
using Pudding.Contracts.Computer;
using PuddingComputer.Windows;

namespace PuddingComputer.WindowsTests;

[TestClass]
[TestCategory("Component.PuddingComputer.Windows")]
public sealed class DesktopInputTests
{
    internal static DesktopWindowState State => new(100, 20, 123, 3, new(-100, 0, 800, 600),
        new(-100, 30, 800, 570), 96, true, false, 100, 100, 100, 100, 0, 0, 0);

    [TestMethod]
    public void RejectsBackgroundCoveredAndReplacedWindowsBeforePublishingPixels()
    {
        bool CanSee(DesktopWindowState current) => ComputerDesktopSession.CanObserve(State, current, State.ClientBounds, _ => 100);
        Assert.IsTrue(CanSee(State));
        Assert.IsFalse(CanSee(State with { ForegroundRoot = 200 }));
        Assert.IsFalse(CanSee(State with { ProcessStartTimeUtcTicks = 124 }));
        Assert.IsFalse(CanSee(State with { Minimized = true }));
        Assert.IsFalse(ComputerDesktopSession.CanObserve(State, State, State.ClientBounds, p => p.X == 300 ? 200 : 100));
        Assert.IsFalse(CanSee(State with { Dpi = 120 }));
        Assert.IsFalse(CanSee(State with { ClientBounds = new(0, 0, 800, 570) }));
        Assert.IsFalse(CanSee(State with { ProcessId = 21 }));
    }

    [TestMethod]
    public void ReadOnlySamplerRejectsOversizeBeforeCaptureAndCannotMintClickIds()
    {
        var session = new ComputerDesktopSession();
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            session.SampleClient(State with { ClientBounds = new(0, 0, int.MaxValue, int.MaxValue) }));
        Assert.AreEqual("observation_missing_or_wrong_owner",
            session.ClickObservation("sample", "no-observation", 1, null).Receipt.ErrorCode);
    }

    [TestMethod]
    public void InputLayoutIncludesMouseUnionOnBothArchitectures()
    {
        Assert.AreEqual(IntPtr.Size == 8 ? 40 : 28, Marshal.SizeOf<NativeDesktopInput>());
        Assert.AreEqual(IntPtr.Size == 8 ? 8 : 4, Marshal.OffsetOf<NativeDesktopInput>(nameof(NativeDesktopInput.Data)).ToInt32());
    }

    [TestMethod]
    public void ChromiumRootFocusWithoutNativeCaretIsAllowedButNeverVerified()
    {
        var fake = new FakeDesktopInputPlatform();
        var result = new WindowsDesktopInput(fake).TypeText(100, "a中");
        Assert.AreEqual(ComputerCompletion.Dispatched, result.Receipt.Completion);
        Assert.AreEqual(ComputerVerification.Unverified, result.Receipt.Verification);
        Assert.AreEqual(4, result.Receipt.SubmittedInputCount);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    public void KeyboardRefusesFocusInAnotherRoot()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { Focus = 200, FocusRoot = 200 } };
        var result = new WindowsDesktopInput(fake).Key(100, "Ctrl+V");
        Assert.AreEqual(ComputerCompletion.Blocked, result.Receipt.Completion);
        Assert.HasCount(0, fake.Sends);
    }

    [TestMethod]
    public void ClickRefusesAnotherWindowEvenWhenPointerCanMoveThere()
    {
        var fake = new FakeDesktopInputPlatform { Hit = 200 };
        var result = new WindowsDesktopInput(fake).Click(100, new(10, 100), steps: 1);
        Assert.AreEqual("unexpected_window_at_point", result.Receipt.ErrorCode);
        Assert.HasCount(0, fake.Sends);
    }

    [TestMethod]
    public void ClickChecksLandingAndDoesNotClickClampedCoordinates()
    {
        var fake = new FakeDesktopInputPlatform { ClampCursor = true };
        var result = new WindowsDesktopInput(fake).Click(100, new(10, 100), steps: 1);
        Assert.AreEqual("cursor_did_not_land", result.Receipt.ErrorCode);
        Assert.HasCount(0, fake.Sends);
    }

    [TestMethod]
    public void ClickRechecksOwnershipAfterMovement()
    {
        var fake = new FakeDesktopInputPlatform { OccludeOnMove = true };
        var result = new WindowsDesktopInput(fake).Click(100, new(10, 100), steps: 1);
        Assert.AreEqual("unexpected_window_at_point", result.Receipt.ErrorCode);
        Assert.HasCount(0, fake.Sends);
    }

    [TestMethod]
    public void PartialChordKeepsCountReleasesKeysAndNeverReplaysChord()
    {
        var fake = new FakeDesktopInputPlatform { AcceptCount = 1 };
        var result = new WindowsDesktopInput(fake).Key(100, "Ctrl+V");
        Assert.AreEqual(ComputerCompletion.Failed, result.Receipt.Completion);
        Assert.AreEqual(1, result.Receipt.SubmittedInputCount);
        Assert.AreEqual(4, result.Receipt.ExpectedInputCount);
        Assert.IsFalse(result.Receipt.SafeToRetry);
        Assert.HasCount(2, fake.Sends);
        Assert.HasCount(1, fake.Sends[1]);
        Assert.AreEqual((ushort)0x11, fake.Sends[1][0].Data.Key.VirtualKey);
        Assert.IsFalse(fake.Sends[1][0].IsDown);
    }

    [TestMethod]
    public void ExistingPhysicalModifierBlocksShortcutWithoutChangingKeyState()
    {
        var fake = new FakeDesktopInputPlatform { Modifiers = true };
        Assert.AreEqual("modifier_already_pressed", new WindowsDesktopInput(fake).Key(100, "Ctrl+V").Receipt.ErrorCode);
        Assert.HasCount(0, fake.Sends);
    }

    [TestMethod]
    public void ForegroundLossAfterDispatchIsNotReportedAsSafeToRetry()
    {
        var fake = new FakeDesktopInputPlatform { LoseFocusOnSend = true };
        var result = new WindowsDesktopInput(fake).Key(100, "A");
        Assert.AreEqual("foreground_changed", result.Receipt.ErrorCode);
        Assert.IsTrue(result.Receipt.MayHaveSideEffects);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    public void LostWindowAfterDispatchPreservesAcceptedCountAndUnknownOutcome()
    {
        var fake = new FakeDesktopInputPlatform { ThrowInspectAfterSend = true };
        var result = new WindowsDesktopInput(fake).Key(100, "A");
        Assert.AreEqual(ComputerCompletion.Unknown, result.Receipt.Completion);
        Assert.AreEqual(2, result.Receipt.SubmittedInputCount);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    public void ChordValidationHappensBeforeDispatch()
    {
        var fake = new FakeDesktopInputPlatform();
        Assert.ThrowsExactly<ArgumentException>(() => new WindowsDesktopInput(fake).Key(100, "Ctrl+Ctrl+V"));
        Assert.HasCount(0, fake.Sends);
    }

    [TestMethod]
    public void OldObservationCannotSurviveGeometryIdentityOrTimeChanges()
    {
        var now = DateTimeOffset.UtcNow;
        var observation = new DesktopObservation("obs", State, new(State.ClientBounds, 800, 570, ComputerCaptureMode.ScreenPixels, true), [], 0, now, now.AddSeconds(45), [], []);
        Assert.IsNull(ComputerDesktopSession.ValidateObservation(observation, State, now));
        Assert.AreEqual("window_geometry_changed", ComputerDesktopSession.ValidateObservation(observation, State with { Dpi = 144 }, now));
        Assert.AreEqual("window_geometry_changed", ComputerDesktopSession.ValidateObservation(observation, State with { ClientBounds = new(20, 20, 800, 570) }, now));
        Assert.AreEqual("window_identity_changed", ComputerDesktopSession.ValidateObservation(observation, State with { ProcessStartTimeUtcTicks = 456 }, now));
        Assert.AreEqual("observation_expired", ComputerDesktopSession.ValidateObservation(observation, State, now.AddSeconds(45)));
    }

    [TestMethod]
    public void BusyDesktopBlocksFocusTypingAndClickBeforeDispatch()
    {
        var fake = new FakeDesktopInputPlatform { Busy = true };
        var input = new WindowsDesktopInput(fake);
        Assert.AreEqual("user_active", input.Focus(100).Receipt.ErrorCode);
        Assert.AreEqual("user_active", input.TypeText(100, "text").Receipt.ErrorCode);
        Assert.AreEqual("user_active", input.Click(100, new(10, 100)).Receipt.ErrorCode);
        Assert.IsEmpty(fake.Sends);
        Assert.AreEqual(default, fake.Position);
    }

    [TestMethod]
    [DataRow(true, 1, "focused_editor_read_only")]
    [DataRow(false, 0, "editor_caret_missing")]
    public void RejectsTypingBeforeSendingWhenNativeEditorCannotAcceptIt(bool readOnly, int caret, string reason)
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { EditReadOnly = readOnly, Caret = caret } };
        var input = new WindowsDesktopInput(fake);
        foreach (var result in new[] { input.Key(100, "4"), input.Key(100, "Ctrl+V"), input.TypeText(100, "abc") })
        {
            Assert.AreEqual(ComputerCompletion.Blocked, result.Receipt.Completion);
            StringAssert.StartsWith(result.Receipt.ErrorCode!, reason);
        }
        Assert.IsEmpty(fake.Sends);
    }

    [TestMethod]
    public void AllowsTypingWithWritableCaretAndSkipsRedundantFocus()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { EditReadOnly = false, Caret = 2 } };
        var input = new WindowsDesktopInput(fake);
        Assert.AreEqual(ComputerCompletion.Verified, input.Focus(100).Receipt.Completion);
        Assert.AreEqual(0, fake.Activations);
        Assert.AreEqual(ComputerCompletion.Dispatched, input.Key(100, "4").Receipt.Completion);
    }

    [TestMethod]
    public void FocusRequiresSameWindowInstanceAfterActivation()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { ForegroundRoot = 555 }, ReplaceOnActivate = true };
        var result = new WindowsDesktopInput(fake).Focus(100);
        Assert.AreEqual("window_changed", result.Receipt.ErrorCode);
        Assert.IsEmpty(fake.Sends);
    }

    [TestMethod]
    public void OnlyExplicitRepairRequestsASwitchAndStillVerifiesFocus()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { ForegroundRoot = 555 } };
        var input = new WindowsDesktopInput(fake);
        input.Focus(100);
        Assert.AreEqual(0, fake.Switches);
        fake.Modifiers = true;
        input.Focus(100, true);
        Assert.AreEqual(0, fake.Switches);
        fake.Modifiers = false;
        Assert.AreEqual(ComputerVerification.Failed, input.Focus(100, true).Receipt.Verification);
        Assert.AreEqual(1, fake.Switches);
        fake.AcceptSwitch = true;
        Assert.AreEqual(ComputerVerification.Passed, input.Focus(100, true).Receipt.Verification);
        Assert.AreEqual(2, fake.Switches);
        Assert.IsEmpty(fake.Sends);
    }

    [TestMethod]
    public void DoesNotSwitchIfIdentityChangedDuringFocus()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { ForegroundRoot = 555 }, ReplaceOnActivate = true };
        new WindowsDesktopInput(fake).Focus(100, true);
        Assert.AreEqual(0, fake.Switches);
    }

    [TestMethod]
    public void HeldKeyUsesScanCodeAndReleasesOnlyThatKey()
    {
        var fake = new FakeDesktopInputPlatform();
        var result = new WindowsDesktopInput(fake).Key(100, "W", holdMs: 15);
        Assert.AreEqual(ComputerCompletion.Dispatched, result.Receipt.Completion);
        Assert.HasCount(2, fake.Sends);
        var down = fake.Sends[0].Single().Data.Key;
        var up = fake.Sends[1].Single().Data.Key;
        Assert.AreNotEqual((ushort)0, down.Scan);
        Assert.AreEqual(8u, down.Flags);
        Assert.AreEqual(down.Scan, up.Scan);
        Assert.AreEqual(10u, up.Flags);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    public void HeldClickAlwaysReleasesAfterCancellation()
    {
        using var cancel = new CancellationTokenSource();
        var fake = new FakeDesktopInputPlatform { OnDown = cancel.Cancel };
        var result = new WindowsDesktopInput(fake).Click(100, new(10, 100), 1, ct: cancel.Token, holdMs: 180);
        Assert.AreEqual("cancelled_after_input", result.Receipt.ErrorCode);
        Assert.IsFalse(result.Receipt.SafeToRetry);
        Assert.HasCount(2, fake.Sends);
        Assert.AreEqual(2u, fake.Sends[0].Single().Data.Mouse.Flags);
        Assert.AreEqual(4u, fake.Sends[1].Single().Data.Mouse.Flags);
    }

    [TestMethod]
    public void HeldInputStopsAndReleasesOnFocusLossOrVanishedWindow()
    {
        foreach (var gone in new[] { false, true })
        {
            var fake = new FakeDesktopInputPlatform { LoseFocusOnSend = true, ThrowInspectAfterSend = gone };
            var result = new WindowsDesktopInput(fake).Key(100, "Enter", holdMs: 150);
            Assert.AreEqual(gone ? ComputerCompletion.Unknown : ComputerCompletion.Failed, result.Receipt.Completion);
            Assert.IsFalse(result.Receipt.SafeToRetry);
            Assert.HasCount(2, fake.Sends);
            Assert.IsFalse(fake.Sends[1].Single().IsDown);
        }
    }

    [TestMethod]
    public void HoldRejectsOutOfRangeChordDoubleClickAndPhysicalInput()
    {
        var fake = new FakeDesktopInputPlatform { AlreadyPressed = true };
        var input = new WindowsDesktopInput(fake);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => input.Key(100, "W", holdMs: 1001));
        Assert.ThrowsExactly<ArgumentException>(() => input.Key(100, "Ctrl+W", holdMs: 1));
        Assert.ThrowsExactly<ArgumentException>(() => input.Key(100, "Win", holdMs: 1));
        Assert.ThrowsExactly<ArgumentException>(() => input.Key(100, "Meta", holdMs: 1));
        Assert.AreEqual(ComputerCompletion.Blocked, input.Key(100, "Shift", holdMs: 90).Receipt.Completion);
        Assert.ThrowsExactly<ArgumentException>(() => input.Click(100, new(10, 100), clicks: 2, holdMs: 1));
        Assert.AreEqual(ComputerCompletion.Blocked, input.Key(100, "W", holdMs: 50).Receipt.Completion);
        Assert.AreEqual(ComputerCompletion.Blocked, input.Click(100, new(10, 100), holdMs: 50).Receipt.Completion);
        Assert.IsEmpty(fake.Sends);
    }

    [TestMethod]
    public void RejectedDownDoesNotReleaseSomeoneElsesInput()
    {
        var fake = new FakeDesktopInputPlatform { AcceptCount = 0 };
        var result = new WindowsDesktopInput(fake).Key(100, "Space", holdMs: 15);
        Assert.AreEqual(ComputerCompletion.Failed, result.Receipt.Completion);
        Assert.HasCount(1, fake.Sends);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    [DataRow("Shift", 0x2A)]
    [DataRow("Ctrl", 0x1D)]
    [DataRow("Control", 0x1D)]
    [DataRow("Alt", 0x38)]
    public void SingleModifierIsHeldAndReleasedWithMatchingScanCode(string key, int scan)
    {
        var fake = new FakeDesktopInputPlatform();
        var result = new WindowsDesktopInput(fake).Key(100, key, holdMs: 90);
        Assert.AreEqual(ComputerCompletion.Dispatched, result.Receipt.Completion);
        Assert.AreEqual(2, result.Receipt.SubmittedInputCount);
        Assert.IsFalse(result.Receipt.SafeToRetry);
        Assert.HasCount(2, fake.Sends);
        Assert.IsGreaterThanOrEqualTo(90L, fake.HoldTime.ElapsedMilliseconds);
        var down = fake.Sends[0].Single().Data.Key;
        var up = fake.Sends[1].Single().Data.Key;
        Assert.AreEqual((ushort)scan, down.Scan);
        Assert.AreEqual(8u, down.Flags);
        Assert.AreEqual(down.Scan, up.Scan);
        Assert.AreEqual(10u, up.Flags);
    }

    [TestMethod]
    public void ShiftHoldRespectsPhysicalModifiersAndReleasesOnCancellation()
    {
        using var cancel = new CancellationTokenSource();
        var fake = new FakeDesktopInputPlatform { Modifiers = true, OnDown = cancel.Cancel };
        var input = new WindowsDesktopInput(fake);
        Assert.AreEqual("modifier_already_pressed", input.Key(100, "Shift", holdMs: 90).Receipt.ErrorCode);
        Assert.IsEmpty(fake.Sends);
        fake.Modifiers = false;
        var result = input.Key(100, "Shift", cancel.Token, 90);
        Assert.AreEqual("cancelled_after_input", result.Receipt.ErrorCode);
        Assert.IsFalse(result.Receipt.SafeToRetry);
        Assert.HasCount(2, fake.Sends);
        Assert.IsFalse(fake.Sends[1].Single().IsDown);
    }

    [TestMethod]
    [DataRow("left", 2, 4)]
    [DataRow("right", 8, 16)]
    public void SdlSingleClickSpansFramesAfterLanding(string button, int down, int up)
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { FocusClass = "SDL_app" } };
        var target = new ScreenPoint(70, 120);
        ScreenPoint? landed = null;
        fake.OnDown = () => landed = fake.Position;
        var result = new WindowsDesktopInput(fake).Click(100, target, steps: 1, button: button);
        Assert.AreEqual(ComputerCompletion.Dispatched, result.Receipt.Completion);
        Assert.AreEqual(target, landed);
        Assert.HasCount(2, fake.Sends);
        Assert.AreEqual((uint)down, fake.Sends[0].Single().Data.Mouse.Flags);
        Assert.AreEqual((uint)up, fake.Sends[1].Single().Data.Mouse.Flags);
        Assert.IsGreaterThanOrEqualTo(80L, fake.HoldTime.ElapsedMilliseconds);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    public void SdlOrdinaryKeyUsesScanCodeAndExplicitHoldTakesPrecedence()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { FocusClass = "SDL_app" } };
        var input = new WindowsDesktopInput(fake);
        input.Key(100, "X");
        Assert.HasCount(2, fake.Sends);
        Assert.AreEqual(8u, fake.Sends[0].Single().Data.Key.Flags);
        Assert.AreEqual(10u, fake.Sends[1].Single().Data.Key.Flags);
        Assert.IsGreaterThanOrEqualTo(80L, fake.HoldTime.ElapsedMilliseconds);
        input.Click(100, new(10, 100), steps: 1, holdMs: 140);
        Assert.IsGreaterThanOrEqualTo(140L, fake.HoldTime.ElapsedMilliseconds);
    }

    [TestMethod]
    public void SdlDefaultHoldStillChecksPhysicalInputAndReleasesOnFocusLoss()
    {
        var fake = new FakeDesktopInputPlatform { Window = State with { FocusClass = "SDL_app" }, AlreadyPressed = true };
        var input = new WindowsDesktopInput(fake);
        Assert.AreEqual("user_active", input.Click(100, new(10, 100), steps: 1).Receipt.ErrorCode);
        Assert.AreEqual("user_active", input.Key(100, "X").Receipt.ErrorCode);
        Assert.IsEmpty(fake.Sends);
        Assert.AreEqual(default, fake.Position);
        fake.AlreadyPressed = false;
        fake.LoseFocusOnSend = true;
        var result = input.Click(100, new(10, 100), steps: 1);
        Assert.AreEqual("target_changed_during_hold", result.Receipt.ErrorCode);
        Assert.HasCount(2, fake.Sends);
        Assert.IsFalse(fake.Sends[1].Single().IsDown);
        Assert.IsFalse(result.Receipt.SafeToRetry);
    }

    [TestMethod]
    public void DesktopTapsAndSdlDoubleClicksChordsAndTextRemainBatched()
    {
        var fake = new FakeDesktopInputPlatform();
        var input = new WindowsDesktopInput(fake);
        input.Click(100, new(10, 100), steps: 1);
        input.Key(100, "X");
        fake.Window = State with { FocusClass = "SDL_app" };
        input.Click(100, new(10, 100), steps: 1, clicks: 2);
        input.Key(100, "Ctrl+X");
        input.Key(100, "Win");
        input.TypeText(100, "文");
        CollectionAssert.AreEqual(new[] { 2, 2, 4, 4, 2, 2 }, fake.Sends.Select(s => s.Length).ToArray());
    }

    private sealed class FakeDesktopInputPlatform : IWindowsInputPlatform
    {
        public DesktopWindowState Window = State;
        public long Hit = 100;
        public bool ClampCursor, OccludeOnMove, Modifiers, LoseFocusOnSend, ThrowInspectAfterSend;
        public int? AcceptCount;
        public ScreenPoint Position;
        public List<NativeDesktopInput[]> Sends { get; } = [];
        public DesktopWindowState Inspect(long handle) => ThrowInspectAfterSend && Sends.Count > 0
            ? throw new InvalidOperationException("Window closed") : Window;
        public int Activations, Switches;
        public bool AcceptSwitch;
        public void RequestSwitch(long handle)
        {
            Switches++;
            if (AcceptSwitch) Window = State;
        }
        public bool ReplaceOnActivate;
        public void Activate(long handle, bool repairNativeFocus)
        {
            Activations++;
            if (ReplaceOnActivate) Window = State with { ProcessStartTimeUtcTicks = 998 };
        }
        public ScreenPoint Cursor() => Position;
        public bool Move(ScreenPoint point) { Position = ClampCursor ? new(0, 0) : point; if (OccludeOnMove) Hit = 200; return true; }
        public long HitRoot(ScreenPoint point) => Hit;
        public bool OnMonitor(ScreenPoint point) => true;
        public bool Busy;
        public bool WaitForQuiet(CancellationToken ct) => !Busy;
        public bool HasPressedModifiers() => Modifiers;
        public bool AlreadyPressed;
        public Action? OnDown;
        public System.Diagnostics.Stopwatch HoldTime { get; } = new();
        public bool IsDown(int virtualKey) => AlreadyPressed;
        public (int Submitted, int? Error) Send(NativeDesktopInput[] inputs)
        {
            Sends.Add(inputs);
            if (inputs[0].IsDown) { HoldTime.Restart(); OnDown?.Invoke(); }
            else HoldTime.Stop();
            if (LoseFocusOnSend) Window = Window with { ForegroundRoot = 200 };
            return (AcceptCount ?? inputs.Length, AcceptCount.HasValue ? 5 : null);
        }
        public IDisposable EnterCoordinates() => new FakeCoordinateScope();
        private sealed class FakeCoordinateScope : IDisposable { public void Dispose() { } }
    }
}
