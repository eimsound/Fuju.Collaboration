using Fuju.Accessibility;
using Fuju.Input;
using Fuju.Platform;

namespace Fuju.Collaboration;

/// <summary>
/// Listens to a window for the shared areas in it, and to every popup opened from it: what the person does there, when a
/// layout is done, and whether something is held or composed.
/// </summary>
internal sealed class WindowWatch : WindowInputObserver
{
    private static readonly WindowExtensionSlot<WindowWatch> s_slot = new();

    private readonly WindowHost _host, _top;
    private readonly List<uint> _down = []; // The fingers on the screen, and 0 for a mouse with its main button pressed.
    private bool _isUnclaimed; // No node has got the press yet.
    private bool _isComposing; // From the start, which can be frames before there is a text. A password never shows it.
    private AreaNode? _held;

    private WindowWatch(WindowHost host)
    {
        _host = host;
        _top = host.TopLevel;
        AskForFrame(); // Something may be held or composed already.
    }

    /// <summary>The areas that have a node in this very window, not in its popups.</summary>
    public List<AreaNode> Areas { get; } = [];

    /// <summary>With a top-level window: the model's window for each set of participants.</summary>
    public List<LocalWindow> Windows { get; } = [];

    public static WindowWatch On(WindowHost host) => host.GetOrCreateExtension(s_slot, static host => new WindowWatch(host));

    public override void OnPointer(in PointerEvent pointerEvent)
    {
        switch (pointerEvent.Kind)
        {
            case PointerEventKind.Down when _host.HitTest(pointerEvent.Position) is { } hit:
                if (pointerEvent.Button == PointerButton.Primary)
                    Press(hit, pointerEvent.PointerId);
                Operated(hit);
                break;

            // What was pressed hears of it after this, so the window is busy until the next frame.
            case PointerEventKind.Up when pointerEvent.Button == PointerButton.Primary:
                _down.Remove(pointerEvent.PointerId);
                AskForFrame();
                break;

            case PointerEventKind.Cancel:
                if (pointerEvent.PointerId == 0)
                    _down.Clear(); // It stands for all of them.
                else
                    _down.Remove(pointerEvent.PointerId);
                AskForFrame();
                break;
        }
    }

    public override void OnScroll(in ScrollEvent scrollEvent)
    {
        // Neither fingers that rest on a trackpad or leave it, nor what is left of a flick.
        if (!scrollEvent.IsMomentum && (scrollEvent.DeltaX != 0 || scrollEvent.DeltaY != 0))
            Operated(_host.HitTest(scrollEvent.Position));
    }

    public override void OnPinch(in PinchEvent pinchEvent)
    {
        if (pinchEvent.Phase is PinchPhase.Started or PinchPhase.Changed)
            Operated(_host.HitTest(pinchEvent.Position));
    }

    public override void OnKey(in KeyEvent keyEvent)
    {
        if (keyEvent.IsRepeat)
            return;
        AskForFrame(); // After this the key holds a control, or has let it go.
        if (keyEvent.Kind == KeyEventKind.Down && !IsModifier(keyEvent.Key.Named))
            Operated(_host.FocusedNode ?? _host.Root); // A popup need not have a focus to take a key.
    }

    public override void OnTextInput() => Operated(_host.FocusedNode);

    public override void OnCompositionStarted()
    {
        _isComposing = true;
        Occupy();
        Operated(_host.FocusedNode);
    }

    public override void OnCompositionEnded()
    {
        _isComposing = false;
        AskForFrame();
    }

    public override void OnDrop(Node target, Point position) => Operated(target);

    public override void OnAccessibilityAction(Node target, SemanticAction action)
    {
        // A screen reader takes the focus along and shows tooltips as it goes over the elements, like a pointer that moves.
        if (action is not (SemanticAction.Focus or SemanticAction.Blur or SemanticAction.ShowTooltip or SemanticAction.HideTooltip))
            Operated(target);
    }

    public override void OnFocusChanged(bool focused) => AskForFrame(); // A window that loses it lets go of what a key held.

    public override void OnFrameStart(TimeSpan timestamp)
    {
        // The window keeps a press that closes a popup for itself, and its release can be lost with the popup.
        if (_isUnclaimed)
            _down.Clear();
        _isUnclaimed = false;
        if (_down.Count == 0)
        {
            _held?.Release();
            _held = null;
        }

        bool isBusy = IsBusy(_top);
        List<LocalWindow> windows = On(_top).Windows;
        for (int i = 0; i < windows.Count; i++) // A page that waited may open now, and add to them.
            windows[i].Window.IsBusy = isBusy;
    }

    public override void OnAfterLayout()
    {
        foreach (WindowHost popup in _host.OpenPopupHosts)
            On(popup);
        for (int i = 0; i < Areas.Count; i++)
            Areas[i].AfterLayout();
        for (int i = 0; i < Windows.Count; i++)
            Windows[i].AfterLayout();
    }

    public override void OnClosed()
    {
        foreach (LocalWindow window in Windows)
            window.Window.Dispose();
        Windows.Clear();
        if (_top != _host)
            AskForFrame(); // What was held or composed in the popup is gone with it.
    }

    /// <summary>The person did something at a node, which counts in a shared area and in what was opened from one.</summary>
    private static void Operated(Node? at)
    {
        if (at is not null)
            AreaNode.Around(at)?.Shared?.Operated();
    }

    private static bool IsBusy(WindowHost host)
    {
        if (host.GetExtension(s_slot) is { } watch && (watch._down.Count > 0 || watch._isComposing))
            return true;
        if (host.FocusedNode is { IsPressed: true } or ITextInputTarget { Content.CompositionLength: > 0 })
            return true; // Held by a key, or composed in since before anything here was shared.
        foreach (WindowHost popup in host.OpenPopupHosts)
        {
            if (IsBusy(popup))
                return true;
        }

        return false;
    }

    private static bool IsModifier(NamedKey key) => key is NamedKey.Shift or NamedKey.Control or NamedKey.Alt
        or NamedKey.AltGraph or NamedKey.Meta or NamedKey.Fn or NamedKey.CapsLock or NamedKey.NumLock;

    private void Press(Node hit, uint pointer)
    {
        if (_down.Count == 0)
        {
            Node outermost = hit;
            while (outermost.Parent is { } parent)
                outermost = parent;
            Claim.Watch(outermost, this);
            _isUnclaimed = true;
            AskForFrame();
        }

        if (!_down.Contains(pointer))
            _down.Add(pointer);
        Occupy();
        _held?.Release();
        _held = AreaNode.Around(hit);
        _held?.Hold(hit);
    }

    /// <summary>Has a page that opens wait from now on, until a frame finds that nothing is held or composed any more.</summary>
    private void Occupy()
    {
        foreach (LocalWindow window in On(_top).Windows)
            window.Window.IsBusy = true;
    }

    /// <summary>
    /// Asks for a frame, to look again at its start. To repaint something would not do: within a frame, that frame paints
    /// it and no other follows.
    /// </summary>
    private void AskForFrame() => _top.Window.RequestFrame();

    /// <summary>
    /// Tells that a node got a press. It does not tell of the release: a node counts as pressed only while the pointer is
    /// over it and has not begun to pan.
    /// </summary>
    private sealed class Claim : Node
    {
        private readonly Node _node;
        private readonly WindowWatch _watch;

        private Claim(Node node, WindowWatch watch)
        {
            _node = node;
            _watch = watch;
            MarkAsFragment();
        }

        public static void Watch(Node node, WindowWatch watch)
        {
            for (Node? fragment = node.AttachedFragment; fragment is not null; fragment = fragment.AttachedFragment)
            {
                if (fragment is Claim)
                    return;
            }

            var claim = new Claim(node, watch);
            node.AttachFragment(claim);
            node.AddInteractionFollower(claim);
        }

        protected override void OnStateSourceChanged()
        {
            if (_node.IsPressed)
                _watch._isUnclaimed = false;
        }
    }
}
