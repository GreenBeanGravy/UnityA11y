using System;
using System.Collections.Generic;
using UnityEngine;
using UnityA11y.AccessKitInterop;
using UnityA11y.Core;

namespace UnityA11y.Unity
{
    /// <summary>
    /// The driver. Owns the AccessKit bridge, the registered UI sources and the
    /// navigation controller, and pumps them from <see cref="Tick"/>.
    ///
    /// On Mono it is a MonoBehaviour and Unity calls Tick from Update. Under IL2CPP a
    /// MonoBehaviour defined in a mod has to be registered with the IL2CPP class injector
    /// before AddComponent works, so there it is a plain object and the host calls
    /// <see cref="Tick"/> from its own per-frame callback (MelonMod.OnUpdate) and
    /// <see cref="Dispose"/> when the game quits.
    ///
    /// Threading invariant that everything else depends on: the snapshot is only
    /// ever mutated from Tick() and FlushFocus(), and AccessKit's activation handler
    /// and update factory only ever run on the window thread, which is the same
    /// thread, between those calls (or inside PumpSentMessages, which they call only
    /// while the snapshot is whole). Nothing here is safe to call from a worker.
    /// </summary>
    public sealed class A11yRuntime
#if IL2CPP
        : IDisposable
#else
        : MonoBehaviour, IDisposable
#endif
    {
        /// <summary>
        /// Reserved node ids. Sources must not use these, nor the last few before ulong.MaxValue,
        /// where the other announcers are.
        /// </summary>
        public const ulong RootId = 1;
        public const ulong AnnouncerId = 2;

        public static A11yRuntime Instance { get; private set; }

        private readonly List<IUiSource> _sources = new List<IUiSource>();
        private readonly AccessSnapshot _snapshot = new AccessSnapshot();
        private readonly AccessNode _refreshScratch = new AccessNode();
        private readonly AccessNode[] _announcers = new AccessNode[4];
        private AccessKitBridge _bridge;
        private IFocusOwner _nav;
        private IUiSource _active;
        private int _lastRingIndex;
        private float _nextPollAt;
        private int _nextAnnouncer;

        /// <summary>Safety-net rebuild for sources whose IsDirty is imperfect.</summary>
        public float PollInterval = 0.5f;

        /// <summary>
        /// Answer the screen reader's messages to the game window at the start of
        /// <see cref="Tick"/> and the end of <see cref="FlushFocus"/> as well as at Unity's own
        /// pump, once a frame (see AccessKitBridge.PumpSentMessages). Measured on Super Auto
        /// Pets at 60 fps: finding the provider 67 ms to 18, the window's parent 17 ms to 2.
        /// </summary>
        public bool PumpWindowMessages = true;

        /// <summary>
        /// Whether to poll the focused node every frame for value changes. This is
        /// what makes a slider announce while you hold the arrow key. Cheap: one
        /// node, not the tree.
        /// </summary>
        public bool RefreshFocusedNode = true;

#if IL2CPP
        // Debug.Log from a thread IL2CPP does not know about crashes the process, and the bridge
        // logs from UIA threads. Hosts replace this with their own logger (MelonLogger is safe).
        public Action<string> Log = msg => Console.WriteLine("[UnityA11y] " + msg);
#else
        public Action<string> Log = msg => Debug.Log("[UnityA11y] " + msg);
#endif

        public IFocusOwner Focus => _nav;

        /// <summary>The built-in controller, or null when the host owns navigation.</summary>
        public NavigationController Navigation => _nav as NavigationController;

        public IUiSource ActiveSource => _active;
        public bool BridgeRunning => _bridge != null && _bridge.IsRunning;

        /// <summary>The adapter, for diagnostics. Null before Initialize.</summary>
        public AccessKitBridge Bridge => _bridge;

        /// <summary>
        /// Start the runtime with the built-in navigation controller, which TAKES OVER
        /// the keyboard: it suppresses the host's navigation and polls keys itself.
        /// Registers the generic uGUI scanner.
        /// </summary>
        public static A11yRuntime Create(INavigationSuppressor suppressor = null)
        {
            return Create(null, suppressor, registerUGuiSource: true);
        }

        /// <summary>
        /// Start the runtime as a pure provider, leaving navigation to the host.
        ///
        /// Pass an <see cref="ExternalFocusOwner"/> and, normally,
        /// <paramref name="registerUGuiSource"/> = false: a host with its own authored
        /// reading order does not want the generic scanner's geometric guess competing
        /// with it.
        ///
        /// Nothing is suppressed and no keys are polled in this mode, so the host's
        /// navigation behaves exactly as it did before this library was loaded.
        /// </summary>
        public static A11yRuntime Create(IFocusOwner focusOwner,
                                         INavigationSuppressor suppressor,
                                         bool registerUGuiSource)
        {
            if (Instance != null) return Instance;
#if IL2CPP
            var runtime = new A11yRuntime();
#else
            var go = new GameObject("UnityA11yRuntime");
            DontDestroyOnLoad(go);
            go.hideFlags = HideFlags.HideAndDontSave;
            var runtime = go.AddComponent<A11yRuntime>();
#endif
            runtime.Initialize(focusOwner, suppressor, registerUGuiSource);
            return runtime;
        }

        private void Initialize(IFocusOwner focusOwner, INavigationSuppressor suppressor,
                                bool registerUGuiSource)
        {
            Instance = this;
            A11yLog.Sink = m => Log(m);

            _bridge = new AccessKitBridge { Log = m => Log(m) };
            if (!_bridge.Start())
            {
                Log("AccessKit bridge failed to start. Navigation still works, " +
                    "but nothing will be announced.");
            }

            if (focusOwner != null)
            {
                // Host-owned navigation. Engage() is still called so a custom owner can
                // do its own setup, but the built-in suppressor is never constructed:
                // nothing here touches EventSystem.sendNavigationEvents.
                _nav = focusOwner;
            }
            else
            {
                var controller = new NavigationController(suppressor);
                controller.RepeatRequested += RepeatFocused;
                _nav = controller;
            }

            _nav.FocusChanged += OnFocusChanged;
            _nav.Engage();

            if (registerUGuiSource) Register(new UGuiSource());
        }

        public void Register(IUiSource source)
        {
            if (source == null || _sources.Contains(source)) return;
            _sources.Add(source);
            _sources.Sort((a, b) => b.Priority.CompareTo(a.Priority));
            Log($"Registered UI source '{source.Name}' at priority {source.Priority}.");
        }

        public void Unregister(IUiSource source)
        {
            _sources.Remove(source);
            if (_active == source) _active = null;
        }

        /// <summary>Force a full rebuild on the next frame.</summary>
        public void Invalidate() => _nextPollAt = 0f;

        /// <summary>
        /// Retry attaching to the game window. Returns true once attached.
        ///
        /// Window discovery can legitimately fail on the first attempt: a mod loader runs
        /// plugin entry points during the first scene load, and GetActiveWindow returns
        /// nothing until the window is shown and the process has pumped a message. That is
        /// not a permanent error, so the host is expected to keep calling this for a while
        /// rather than concluding accessibility is unavailable.
        /// </summary>
        public bool TryAttachBridge()
        {
            if (_bridge == null) return false;
            if (_bridge.IsRunning) return true;
            return _bridge.Start();
        }

        // ---- Announcements ------------------------------------------------------

        /// <summary>
        /// Speak something that is not attached to the focused control: a quest
        /// update, a combat message, a validation error.
        ///
        /// Implemented as a UIA live region, which NVDA maps to aria-live
        /// politeness (see UIAHandler.UIALiveSettingtoNVDAAriaLivePoliteness).
        /// Assertive interrupts; polite waits for the current utterance.
        ///
        /// Speech is a strictly serial channel. Rate-limit calls to this
        /// aggressively or you will make the game unusable.
        /// </summary>
        public void Announce(string message, bool assertive = false)
        {
            if (string.IsNullOrEmpty(message)) return;
            int slot = _nextAnnouncer;
            if (!EnsureAnnouncer(slot))
            {
                // No tree yet, so there is no root to parent the announcer to.
                // Adding it anyway would orphan the node, and an orphaned node in
                // a TreeUpdate panics accesskit_consumer, which aborts the process.
                Log("Announce called before the first tree was built; dropped: " + message);
                return;
            }

            // The screen reader fetches the text a moment after the event. Each message gets a
            // node of its own, in turn, or the second of two quick ones would be read twice and
            // the first not at all.
            _nextAnnouncer = (slot + 1) % _announcers.Length;
            var node = _announcers[slot];

            // The same message as last time in this node is no change, so it would not be
            // announced. A trailing space makes it one. It is never spoken, unlike the
            // zero-width space you might reach for first, which some symbol levels
            // do read out.
            node.Value = node.Value == message ? message + " " : message;
            node.Live = assertive ? LiveSetting.Assertive : LiveSetting.Polite;
            _bridge.Push(_snapshot);
        }

        /// <summary>Puts this announcer in the tree, with the text it had if it was there before.</summary>
        private bool EnsureAnnouncer(int slot)
        {
            ulong id = slot == 0 ? AnnouncerId : ulong.MaxValue - (ulong)slot;
            if (_announcers[slot] != null && _snapshot.Contains(id)) return true;

            var root = _snapshot.RootId != 0 ? _snapshot.Find(_snapshot.RootId) : null;
            if (root == null) return false;

            if (_announcers[slot] == null)
                _announcers[slot] = new AccessNode(id, AccessRole.Label) { Focusable = false };
            _snapshot.Add(_announcers[slot]);
            if (!root.Children.Contains(id)) root.Children.Add(id);
            return true;
        }

        /// <summary>Re-announce the focused control without moving focus.</summary>
        public void RepeatFocused()
        {
            if (_nav.CurrentId == 0) return;
            var node = _snapshot.Find(_nav.CurrentId);
            if (node == null) return;

            var parts = new List<string>(4);
            if (!string.IsNullOrEmpty(node.Label)) parts.Add(node.Label);
            string value = node.Value;
            // The text of an edit box is in its lines.
            for (int i = 0; i < node.Children.Count; i++)
            {
                var line = _snapshot.Find(node.Children[i]);
                if (line != null && line.Role == AccessRole.TextRun) value += line.Value;
            }
            if (!string.IsNullOrEmpty(value)) parts.Add(value.Trim());
            if (node.PositionInSet.HasValue && node.SizeOfSet.HasValue)
                parts.Add(node.PositionInSet.Value + " of " + node.SizeOfSet.Value);

            Announce(string.Join(", ", parts.ToArray()), assertive: true);
        }

        // ---- Main loop ----------------------------------------------------------

#if !IL2CPP
        private void Update() => Tick();

        // The host's own Update may run after this one: publish what it moved this frame.
        private void LateUpdate() => FlushFocus();
#endif

        /// <summary>
        /// One frame of work: pick the active source, rebuild or refresh, drain the screen
        /// reader's requests and publish. Call once per frame on the main thread.
        /// </summary>
        public void Tick()
        {
            if (_bridge != null)
            {
                _bridge.StepBack();
                if (_bridge.CloseAsked)
                {
                    // The same as the close button: the game may still say no.
                    _bridge.CloseAsked = false;
                    Application.Quit();
                }
            }

            // Before anything changes the snapshot: a WM_GETOBJECT answered here reads it.
            if (PumpWindowMessages) _bridge?.PumpSentMessages();

            var chosen = SelectSource();
            if (chosen != _active)
            {
                _active = chosen;
                _lastRingIndex = 0;
                Rebuild();
            }
            else if (_active != null && (_active.IsDirty || Time.unscaledTime >= _nextPollAt))
            {
                Rebuild();
            }

            if (_active == null) return;

            _nav.Tick(_active);
            DrainActions();

            bool changed = false;

            if (RefreshFocusedNode && _nav.CurrentId != 0)
                changed |= RefreshFocused();

            // Push when something moved; the differ discards no-op pushes without
            // crossing FFI, so this is cheap.
            if (!PublishFocus() && changed) _bridge.Push(_snapshot);

            TraceFocusPush();
        }

        /// <summary>
        /// Publish a focus move the host made after this frame's <see cref="Tick"/>, in the
        /// same frame instead of the next. Call it from LateUpdate (the Mono flavour does it
        /// itself; under IL2CPP the host calls it, from MelonMod.OnLateUpdate for example).
        /// Cheap: it reads the focus owner and pushes only when focus moved. In an edit box it
        /// also sends the caret, which the box moves after Tick has run.
        ///
        /// A frame matters more than it looks. The screen reader's own requests to the game
        /// window (WM_GETOBJECT, the window's MSAA object) are answered only when Unity reads
        /// its messages, once a frame, and NVDA makes several in a row on a focus change, so
        /// every frame of delay here comes on top of a few more there.
        /// </summary>
        public void FlushFocus()
        {
            if (_active == null || _nav == null) return;
            _nav.Tick(_active);
            if (!PublishFocus()) PublishCaret();
            TraceFocusPush();
            if (PumpWindowMessages) _bridge?.PumpSentMessages();
        }

        /// <summary>
        /// An edit box handles this frame's keys after Tick. NVDA waits about 100 ms for the caret
        /// after each key and then reads where it is, so a caret sent a frame late means the
        /// letter before the right one whenever the game is slow. A key that adds or removes a
        /// line changes the tree itself, hence the rebuild.
        /// </summary>
        private void PublishCaret()
        {
            var live = _snapshot.Find(_nav.CurrentId);
            if (live == null || !live.HasTextSelection) return;
            if (_active.IsDirty) Rebuild();
            else if (RefreshFocused()) _bridge.Push(_snapshot);
        }

        private ulong _rebuiltForFocus;

        /// <summary>
        /// Moves the published focus to the focus owner's control. Focus on a control the tree
        /// does not have yet means a new screen: rebuild now, once per such control, rather than
        /// wait for the source's next change check (a quarter second under IL2CPP). True when
        /// it pushed.
        /// </summary>
        private bool PublishFocus()
        {
            ulong id = _nav.CurrentId;
            if (id == 0 || id == _snapshot.FocusId) return false;

            if (!_snapshot.Contains(id))
            {
                if (id == _rebuiltForFocus) return false;
                _rebuiltForFocus = id;
                Rebuild();
                return _snapshot.FocusId == id;
            }

            _snapshot.FocusId = id;
            _rebuiltForFocus = 0;
            _bridge.Push(_snapshot);
            return true;
        }

        private ulong _lastTracedFocus;

        /// <summary>
        /// One log line per focus change the tree publishes. This is the provider-side half of
        /// "the screen reader did not announce X": a reader announces a screen from the focus
        /// EVENT and the ancestors visible at that instant, so when a title goes unspoken the
        /// question is always which focus ids were pushed, in what order, microseconds apart.
        /// That sequence is unobservable after the fact from anywhere else.
        /// </summary>
        private void TraceFocusPush()
        {
            if (_snapshot.FocusId == _lastTracedFocus) return;
            _lastTracedFocus = _snapshot.FocusId;

            var node = _snapshot.Find(_snapshot.FocusId);
            var root = _snapshot.Find(_snapshot.RootId);
            var first = root != null && root.Children.Count > 0
                ? _snapshot.Find(root.Children[0])
                : null;
            // A flat tree has no screen node: its first child is a control, which this line
            // used to report as the screen ("screen='Scrollbar Vertical'").
            var screen = first != null && !first.Focusable ? first : null;
            Log("focus -> " + _snapshot.FocusId + " '" + (node != null ? node.Label : "<missing>") +
                "' screen='" + (screen != null ? screen.Label : "") + "'");
        }

        private IUiSource SelectSource()
        {
            for (int i = 0; i < _sources.Count; i++)
                if (_sources[i].IsActive) return _sources[i];
            return null;
        }

        /// <summary>
        /// Pull the focused control's current values without rebuilding the tree.
        /// This is the difference between a slider that announces as you drag it
        /// and one that announces half a second later.
        /// </summary>
        private bool RefreshFocused()
        {
            var live = _snapshot.Find(_nav.CurrentId);
            if (live == null) return false;

            bool changed = RefreshNode(_nav.CurrentId);

            // A text field keeps its characters in a TextRun child, so refreshing only the
            // focused node would leave what the user is typing frozen at whatever it was when
            // the tree was last rebuilt. Children are content-refreshed, never re-parented:
            // the child LIST is structural and still belongs to a rebuild.
            for (int i = 0; i < live.Children.Count; i++)
                changed |= RefreshNode(live.Children[i]);

            return changed;
        }

        private bool RefreshNode(ulong id)
        {
            var live = _snapshot.Find(id);
            if (live == null) return false;

            if (!_active.TryRefreshNode(id, _refreshScratch)) return false;
            if (_refreshScratch.ContentHash() == live.ContentHash()) return false;

            // Copy in place: the node object is referenced by the snapshot and by
            // the differ's pending list, so it must not be replaced wholesale.
            live.Role = _refreshScratch.Role;
            live.Label = _refreshScratch.Label;
            live.Description = _refreshScratch.Description;
            live.Value = _refreshScratch.Value;
            live.Placeholder = _refreshScratch.Placeholder;
            live.KeyboardShortcut = _refreshScratch.KeyboardShortcut;
            live.Disabled = _refreshScratch.Disabled;
            live.Selected = _refreshScratch.Selected;
            live.Expanded = _refreshScratch.Expanded;
            live.Toggled = _refreshScratch.Toggled;
            live.Orientation = _refreshScratch.Orientation;
            live.NumericValue = _refreshScratch.NumericValue;
            live.MinNumericValue = _refreshScratch.MinNumericValue;
            live.MaxNumericValue = _refreshScratch.MaxNumericValue;
            live.NumericValueStep = _refreshScratch.NumericValueStep;
            live.PositionInSet = _refreshScratch.PositionInSet;
            live.SizeOfSet = _refreshScratch.SizeOfSet;
            live.Level = _refreshScratch.Level;
            live.RowIndex = _refreshScratch.RowIndex;
            live.ColumnIndex = _refreshScratch.ColumnIndex;
            live.CharacterLengths = _refreshScratch.CharacterLengths;
            live.WordStarts = _refreshScratch.WordStarts;
            live.Direction = _refreshScratch.Direction;
            live.HasTextSelection = _refreshScratch.HasTextSelection;
            live.SelectionAnchorNode = _refreshScratch.SelectionAnchorNode;
            live.SelectionAnchorIndex = _refreshScratch.SelectionAnchorIndex;
            live.SelectionFocusNode = _refreshScratch.SelectionFocusNode;
            live.SelectionFocusIndex = _refreshScratch.SelectionFocusIndex;
            live.HasBounds = _refreshScratch.HasBounds;
            live.X = _refreshScratch.X;
            live.Y = _refreshScratch.Y;
            live.Width = _refreshScratch.Width;
            live.Height = _refreshScratch.Height;
            live.Actions.Clear();
            live.Actions.AddRange(_refreshScratch.Actions);
            // Children are deliberately NOT copied: a change there is structural
            // and must go through a full rebuild, or the diff can orphan a node.

            return true;
        }

        private void Rebuild()
        {
            _nextPollAt = Time.unscaledTime + PollInterval;
            if (_active == null) return;

            _lastRingIndex = Math.Max(_nav.IndexOf(_active.FocusRing), 0);

            try
            {
                _snapshot.FocusId = _nav.CurrentId;
                _active.BuildSnapshot(_snapshot);
            }
            catch (Exception ex)
            {
                Log("BuildSnapshot threw, keeping the previous tree: " + ex);
                return;
            }

            // The source cleared the snapshot, so the announcers have to be re-added.
            for (int i = 0; i < _announcers.Length; i++)
                if (_announcers[i] != null) EnsureAnnouncer(i);

            _nav.Reconcile(_active.FocusRing, _lastRingIndex);
            if (_nav.CurrentId != 0 && _snapshot.Contains(_nav.CurrentId))
                _snapshot.FocusId = _nav.CurrentId;

            _bridge.Push(_snapshot);
        }

        private void OnFocusChanged(ulong id)
        {
            _active?.OnFocusChanged(id);
            if (_snapshot.Contains(id))
            {
                _snapshot.FocusId = id;
                _bridge.Push(_snapshot);
            }
        }

        /// <summary>
        /// Actions arrive from NVDA on an RPC thread and are queued. Unity API
        /// calls are only legal on the main thread, so they are drained here.
        /// </summary>
        private void DrainActions()
        {
            PendingAction action;
            int guard = 0;
            while (_bridge.TryDequeueAction(out action) && guard++ < 32)
            {
                if (action.Action == AccessAction.Focus)
                {
                    _nav.SetFocus(action.TargetNode);
                    continue;
                }

                try
                {
                    _active.PerformAction(action);
                }
                catch (Exception ex)
                {
                    Log("PerformAction threw: " + ex);
                }
            }
        }

#if !IL2CPP
        private void OnDestroy() => Dispose();
#endif

        /// <summary>
        /// Detach from the window and release the keyboard. Under IL2CPP call this from the host's
        /// quit callback: the window procedure points into managed code until it runs.
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _nav?.Release();
            _bridge?.Dispose();
            if (Instance == this) Instance = null;
        }

        private bool _disposed;
    }
}
