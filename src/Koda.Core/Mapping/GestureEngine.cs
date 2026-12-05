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
        public ButtonBinding? Binding;
        public Action? CancelLong;
        public Action? CancelDouble;
        public Action? CancelRepeat;
    }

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
        if (!_states.TryGetValue(btn, out var state))
        {
            state = new ButtonState();
            _states[btn] = state;
        }

        if (state.IsDown) return;
        state.IsDown = true;
        state.LongFired = false;
        state.Binding = binding;

        bool hasDouble = binding.DoubleClick.Kind != ActionKind.None;
        bool hasLong = binding.LongPress.Kind != ActionKind.None;
        bool repeats = binding.LongPress.Kind == ActionKind.RepeatSingleClick &&
                       binding.SingleClick.Kind != ActionKind.None;

        if (state.WaitingSecondClick && hasDouble)
        {
            Cancel(ref state.CancelDouble);
            state.WaitingSecondClick = false;
            state.LongFired = true; // consume upcoming release
            _execute(btn, binding.DoubleClick);
            return;
        }

        if (repeats && !hasDouble)
        {
            _execute(btn, binding.SingleClick);
            state.LongFired = true;
            state.CancelLong = _schedule(LongPressThresholdMs, () => StartRepeat(btn, state));
            return;
        }

        if (!hasDouble && !hasLong)
        {
            if (binding.SingleClick.Kind != ActionKind.None)
                _execute(btn, binding.SingleClick);
            state.LongFired = true;
            return;
        }

        if (hasLong)
        {
            state.CancelLong = _schedule(LongPressThresholdMs, () =>
            {
                if (!state.IsDown || state.Binding is null) return;
                state.LongFired = true;
                if (state.Binding.LongPress.Kind == ActionKind.RepeatSingleClick)
                {
                    _execute(btn, state.Binding.SingleClick);
                    StartRepeat(btn, state);
                }
                else
                {
                    _execute(btn, state.Binding.LongPress);
                }
            });
        }
    }

    public void HandleUp(G9N9NButton btn)
    {
        if (!_states.TryGetValue(btn, out var state) || !state.IsDown) return;
        state.IsDown = false;
        Cancel(ref state.CancelLong);
        Cancel(ref state.CancelRepeat);

        if (state.LongFired || state.Binding is null)
        {
            state.LongFired = false;
            return;
        }

        var binding = state.Binding;
        bool hasDouble = binding.DoubleClick.Kind != ActionKind.None;
        if (!hasDouble)
        {
            if (binding.SingleClick.Kind != ActionKind.None)
                _execute(btn, binding.SingleClick);
            return;
        }

        state.WaitingSecondClick = true;
        state.CancelDouble = _schedule(DoubleClickWindowMs, () =>
        {
            state.WaitingSecondClick = false;
            if (binding.SingleClick.Kind != ActionKind.None)
                _execute(btn, binding.SingleClick);
        });
    }

    public void Reset()
    {
        foreach (var state in _states.Values)
        {
            state.IsDown = false;
            state.LongFired = false;
            state.WaitingSecondClick = false;
            Cancel(ref state.CancelLong);
            Cancel(ref state.CancelDouble);
            Cancel(ref state.CancelRepeat);
        }
        _states.Clear();
    }

    private void StartRepeat(G9N9NButton btn, ButtonState state)
    {
        if (!state.IsDown || state.Binding is null) return;
        var single = state.Binding.SingleClick;
        if (single.Kind == ActionKind.None) return;

        void Tick()
        {
            if (!state.IsDown) return;
            _execute(btn, single);
            state.CancelRepeat = _schedule(RepeatIntervalMs, Tick);
        }

        Tick();
    }

    private static void Cancel(ref Action? cancel)
    {
        var fn = cancel;
        cancel = null;
        try { fn?.Invoke(); } catch { }
    }
}
