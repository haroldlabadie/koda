using Koda.Core.Protocol;

namespace Koda.Core.Mapping;

/// <summary>
/// Clean per-button gesture state machine: SingleClick, DoubleClick, LongPress, and Hold-Repeat.
/// Pure SmartVoice buttons bypass this completely on the ETW fast path for zero latency.
/// </summary>
public sealed class GestureEngine
{
    public const int DoubleClickWindowMs = 260;
    public const int LongPressThresholdMs = 450;
    public const int RepeatIntervalMs = 85;

    public delegate Action ScheduleCallback(int delayMs, Action callback);

    private sealed class ButtonState
    {
        public bool IsDown;
        public bool LongFired;
        public bool WaitingSecondClick;
        public ulong PressGen;
        public ulong DoubleGen;
        public ButtonBinding? Binding;
        public Action? CancelLong;
        public Action? CancelDouble;
        public Action? CancelRepeat;
    }

    private readonly object _lock = new();
    private readonly ScheduleCallback _schedule;
    private readonly Action<G9N9NButton, ActionSpec> _execute;
    private readonly Dictionary<G9N9NButton, ButtonState> _states = new();

    public GestureEngine(ScheduleCallback schedule, Action<G9N9NButton, ActionSpec> execute)
    {
        _schedule = schedule;
        _execute = execute;
    }

    public void HandleDown(ButtonBinding binding)
    {
        var btn = binding.Button;
        ActionSpec? immediateAction = null;
        Action? cancelToRun = null;
        bool scheduleRepeatAfterDelay = false;
        bool scheduleLong = false;
        ButtonState state;
        ulong pressGen;

        lock (_lock)
        {
            if (!_states.TryGetValue(btn, out state!))
            {
                state = new ButtonState();
                _states[btn] = state;
            }

            if (state.IsDown) return;

            bool hasDouble = binding.DoubleClick.Kind != ActionKind.None;
            bool hasLong = binding.LongPress.Kind != ActionKind.None;
            bool repeats = binding.LongPress.Kind == ActionKind.RepeatSingleClick &&
                           binding.SingleClick.Kind != ActionKind.None;

            pressGen = ++state.PressGen;
            state.IsDown = true;
            state.LongFired = false;
            state.Binding = binding;

            if (state.WaitingSecondClick)
            {
                state.WaitingSecondClick = false;
                state.DoubleGen++;
                cancelToRun = TakeCancel(ref state.CancelDouble);

                if (hasDouble)
                {
                    state.LongFired = true; // consume upcoming release
                    immediateAction = binding.DoubleClick;
                    goto Dispatch;
                }
            }

            if (repeats && !hasDouble)
            {
                state.LongFired = true;
                immediateAction = binding.SingleClick;
                scheduleRepeatAfterDelay = true;
                goto Dispatch;
            }

            if (!hasDouble && !hasLong)
            {
                state.LongFired = true;
                if (binding.SingleClick.Kind != ActionKind.None)
                    immediateAction = binding.SingleClick;
                goto Dispatch;
            }

            if (hasLong)
            {
                scheduleLong = true;
            }
        }

    Dispatch:
        InvokeCancelSafe(cancelToRun);

        if (scheduleRepeatAfterDelay)
        {
            var cancel = _schedule(LongPressThresholdMs, () => StartRepeat(btn, state, pressGen));
            StoreOrCancelLong(state, pressGen, cancel);
        }
        else if (scheduleLong)
        {
            var cancel = _schedule(LongPressThresholdMs, () => OnLongTimerElapsed(btn, state, pressGen));
            StoreOrCancelLong(state, pressGen, cancel);
        }

        if (immediateAction is not null)
        {
            _execute(btn, immediateAction);
        }
    }

    public void HandleUp(G9N9NButton btn)
    {
        Action? cancelLong;
        Action? cancelRepeat;
        Action? oldCancelDouble = null;
        ActionSpec? immediateSingle = null;
        bool scheduleDouble = false;
        ButtonState? state;
        ButtonBinding? binding = null;
        ulong doubleGen = 0;

        lock (_lock)
        {
            if (!_states.TryGetValue(btn, out state) || !state.IsDown) return;

            state.IsDown = false;
            state.PressGen++;
            cancelLong = TakeCancel(ref state.CancelLong);
            cancelRepeat = TakeCancel(ref state.CancelRepeat);

            if (state.LongFired || state.Binding is null)
            {
                state.LongFired = false;
                goto Dispatch;
            }

            binding = state.Binding;
            bool hasDouble = binding.DoubleClick.Kind != ActionKind.None;
            if (!hasDouble)
            {
                if (binding.SingleClick.Kind != ActionKind.None)
                    immediateSingle = binding.SingleClick;
                goto Dispatch;
            }

            oldCancelDouble = TakeCancel(ref state.CancelDouble);
            state.WaitingSecondClick = true;
            doubleGen = ++state.DoubleGen;
            scheduleDouble = true;
        }

    Dispatch:
        InvokeCancelSafe(cancelLong);
        InvokeCancelSafe(cancelRepeat);
        InvokeCancelSafe(oldCancelDouble);

        if (scheduleDouble && state is not null && binding is not null)
        {
            var capturedState = state;
            var capturedBinding = binding;
            ulong capturedDoubleGen = doubleGen;
            var cancel = _schedule(DoubleClickWindowMs, () =>
            {
                ActionSpec? delayedSingle = null;
                lock (_lock)
                {
                    if (!capturedState.WaitingSecondClick || capturedState.DoubleGen != capturedDoubleGen) return;
                    capturedState.WaitingSecondClick = false;
                    capturedState.CancelDouble = null;
                    if (capturedBinding.SingleClick.Kind != ActionKind.None)
                        delayedSingle = capturedBinding.SingleClick;
                }

                if (delayedSingle is not null)
                    _execute(btn, delayedSingle);
            });

            bool stale;
            lock (_lock)
            {
                stale = !capturedState.WaitingSecondClick || capturedState.DoubleGen != capturedDoubleGen;
                if (!stale)
                    capturedState.CancelDouble = cancel;
            }
            if (stale) InvokeCancelSafe(cancel);
            return;
        }

        if (immediateSingle is not null)
        {
            _execute(btn, immediateSingle);
        }
    }

    public void Reset()
    {
        List<Action> cancels = [];
        lock (_lock)
        {
            foreach (var state in _states.Values)
            {
                state.IsDown = false;
                state.LongFired = false;
                state.WaitingSecondClick = false;
                state.PressGen++;
                state.DoubleGen++;
                AddIfNotNull(cancels, TakeCancel(ref state.CancelLong));
                AddIfNotNull(cancels, TakeCancel(ref state.CancelDouble));
                AddIfNotNull(cancels, TakeCancel(ref state.CancelRepeat));
            }
            _states.Clear();
        }

        foreach (var cancel in cancels)
            InvokeCancelSafe(cancel);
    }

    private void OnLongTimerElapsed(G9N9NButton btn, ButtonState state, ulong expectedPressGen)
    {
        bool startRepeat = false;
        ActionSpec? longSpec = null;

        lock (_lock)
        {
            if (!state.IsDown || state.PressGen != expectedPressGen || state.Binding is null) return;
            state.CancelLong = null;
            state.LongFired = true;

            if (state.Binding.LongPress.Kind == ActionKind.RepeatSingleClick)
            {
                startRepeat = true;
            }
            else if (state.Binding.LongPress.Kind != ActionKind.None)
            {
                longSpec = state.Binding.LongPress;
            }
        }

        if (startRepeat)
        {
            StartRepeat(btn, state, expectedPressGen);
        }
        else if (longSpec is not null)
        {
            _execute(btn, longSpec);
        }
    }

    private void StartRepeat(G9N9NButton btn, ButtonState state, ulong expectedPressGen)
    {
        void Tick()
        {
            ActionSpec? single = null;
            lock (_lock)
            {
                if (!state.IsDown || state.PressGen != expectedPressGen || state.Binding is null) return;
                state.CancelRepeat = null;
                if (state.Binding.SingleClick.Kind == ActionKind.None) return;
                single = state.Binding.SingleClick;
            }

            _execute(btn, single);

            bool shouldSchedule;
            lock (_lock)
            {
                shouldSchedule = state.IsDown && state.PressGen == expectedPressGen;
            }
            if (!shouldSchedule) return;

            var cancel = _schedule(RepeatIntervalMs, Tick);
            bool stale;
            lock (_lock)
            {
                stale = !state.IsDown || state.PressGen != expectedPressGen;
                if (!stale)
                    state.CancelRepeat = cancel;
            }
            if (stale) InvokeCancelSafe(cancel);
        }

        Tick();
    }

    private void StoreOrCancelLong(ButtonState state, ulong expectedPressGen, Action cancel)
    {
        bool stale;
        lock (_lock)
        {
            stale = !state.IsDown || state.PressGen != expectedPressGen;
            if (!stale)
                state.CancelLong = cancel;
        }
        if (stale) InvokeCancelSafe(cancel);
    }

    private static Action? TakeCancel(ref Action? cancel)
    {
        var fn = cancel;
        cancel = null;
        return fn;
    }

    private static void AddIfNotNull(List<Action> list, Action? action)
    {
        if (action is not null) list.Add(action);
    }

    private static void InvokeCancelSafe(Action? cancel)
    {
        try { cancel?.Invoke(); } catch { }
    }
}
