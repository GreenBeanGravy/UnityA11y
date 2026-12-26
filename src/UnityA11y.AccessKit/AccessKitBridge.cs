using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using UnityA11y.Core;

namespace UnityA11y.AccessKitInterop
{
    /// <summary>
    /// Owns the AccessKit Windows adapter and the game window's WndProc subclass.
    ///
    /// Why not accesskit_windows_subclassing_adapter_new: the header states it
    /// panics if the window is already visible, and it must be created before the
    /// window is first shown. A mod loads long after Unity has created and shown
    /// its window, so we subclass manually and forward WM_GETOBJECT to
    /// accesskit_windows_adapter_handle_wm_getobject ourselves.
    ///
    /// Threading: the WndProc and the activation handler run on the window
    /// thread, which is Unity's main thread. The action handler may be called
    /// from an arbitrary RPC thread, so requests are queued and drained from
    /// Update().
    /// </summary>
    public sealed class AccessKitBridge : IDisposable
    {
        private const int GWLP_WNDPROC = -4;
        private const uint WM_GETOBJECT = 0x003D;
        private const uint WM_ACTIVATE = 0x0006;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_CLOSE = 0x0010;

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
        private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
        private static extern int SetWindowLong32(IntPtr hWnd, int nIndex, int dwNewLong);

        [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
        private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
        private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll", EntryPoint = "CallWindowProcW")]
        private static extern IntPtr CallWindowProc(IntPtr prev, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern IntPtr GetActiveWindow();

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [StructLayout(LayoutKind.Sequential)]
        private struct MSG
        {
            public IntPtr hwnd;
            public uint message;
            public IntPtr wParam;
            public IntPtr lParam;
            public uint time;
            public int x;
            public int y;
        }

        [DllImport("user32.dll", EntryPoint = "PeekMessageW")]
        private static extern bool PeekMessage(out MSG msg, IntPtr hWnd, uint filterMin, uint filterMax, uint remove);

        private const uint PM_NOREMOVE = 0x0000;
        private const uint PM_QS_SENDMESSAGE = 0x00400000;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", EntryPoint = "GetClassNameW", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder className, int maxCount);

        [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
        private static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

        /// <summary>The window class of every Unity player window.</summary>
        private const string UnityWindowClass = "UnityWndClass";

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint code);

        [DllImport("user32.dll")]
        private static extern void NotifyWinEvent(uint eventId, IntPtr hwnd, int idObject, int idChild);

        private const uint EVENT_OBJECT_FOCUS = 0x8005;
        private const int OBJID_CLIENT = -4;
        private const int CHILDID_SELF = 0;

        // Static callbacks: IL2CPP's reverse P/Invoke requires static methods, and
        // a single bridge instance is all we ever need.
        private static AccessKitBridge _instance;

        private IntPtr _hwnd;
        private IntPtr _adapter;
        private IntPtr _prevWndProc;
        private IntPtr _ownWndProc;
        private bool _steppedAside;

        /// <summary>
        /// The player closed the window, and the game has not heard of it. The host has to quit
        /// the game from its own update, where none of our code is on the stack below it, and
        /// set this back to false.
        /// </summary>
        public bool CloseAsked { get; set; }

        // These delegates MUST outlive every native call that can reach them.
        // Letting one be collected produces an access violation minutes later,
        // in an unrelated place, which is a miserable bug to chase.
        private WndProcDelegate _wndProcKeepAlive;
        private static readonly AK.ActivationHandler _activationKeepAlive = OnActivation;
        private static readonly AK.ActionHandler _actionKeepAlive = OnAction;
        private static readonly AK.TreeUpdateFactory _updateFactoryKeepAlive = OnUpdateFactory;

        private readonly TreeDiffer _differ = new TreeDiffer();
        // A plain Queue behind a lock rather than ConcurrentQueue: the latter is
        // absent from the .NET 3.5 Mono profile that older Unity games still use,
        // and the action rate here is a handful per second at most.
        private readonly Queue<PendingAction> _actions = new Queue<PendingAction>();
        private readonly object _actionLock = new object();
        private static uint _ownPid;

        public bool IsRunning { get; private set; }
        public Action<string> Log = _ => { };

        public string ToolkitName
        {
            get { return _differ.ToolkitName; }
            set { _differ.ToolkitName = value; }
        }

        /// <summary>Diagnostics: what the last update actually carried. Log these
        /// when a screen feels sluggish; a full update every frame means some
        /// source is reporting a structural change it should not be.</summary>
        public int LastUpdateNodeCount => _differ.LastNodeCount;
        public bool LastUpdateWasFull => _differ.LastWasFull;

        /// <summary>
        /// Counters for the one question that matters when a screen reader stays silent:
        /// how far down the chain does it get?
        ///
        ///   WndProcMessages == 0     the subclass is not receiving anything at all
        ///   WmGetObject     == 0     no assistive technology has queried this window
        ///   Activations     == 0     it queried, but the adapter never handed back a tree
        ///   UpdateFactory   == 0     it activated, but nothing was ever published to it
        ///
        /// Without these the failure is indistinguishable from "the tree is wrong", which
        /// sends you rewriting node content when the messages were never arriving.
        /// </summary>
        public long WndProcMessages { get; private set; }
        public long WmGetObject { get; private set; }
        public long Activations { get; private set; }
        public long UpdateFactoryCalls { get; private set; }
        public string LastGetObjectOutcome { get; private set; }

        public bool Start()
        {
            if (IsRunning) return true;
            _instance = this;
            _ownPid = (uint)Process.GetCurrentProcess().Id;

            _hwnd = FindGameWindow();
            if (_hwnd == IntPtr.Zero)
            {
                Log("Could not locate the game window; accessibility disabled.");
                return false;
            }

            try
            {
                _adapter = AK.accesskit_windows_adapter_new(_hwnd, true, _actionKeepAlive, IntPtr.Zero);
            }
            catch (DllNotFoundException)
            {
                Log("accesskit.dll not found. Place the x64 build next to the game executable.");
                return false;
            }
            catch (EntryPointNotFoundException ex)
            {
                Log("accesskit.dll is present but has an incompatible API: " + ex.Message);
                return false;
            }

            if (_adapter == IntPtr.Zero)
            {
                Log("accesskit_windows_adapter_new returned null.");
                return false;
            }

            _wndProcKeepAlive = WndProc;
            SetLastError(0);
            _ownWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcKeepAlive);
            _steppedAside = false;
            _prevWndProc = SetWindowProc(_hwnd, _ownWndProc);
            if (_prevWndProc == IntPtr.Zero)
            {
                Log("Failed to subclass the window procedure (error " +
                    Marshal.GetLastWin32Error() + ").");
                AK.accesskit_windows_adapter_free(_adapter);
                _adapter = IntPtr.Zero;
                return false;
            }

            IsRunning = true;
            Log($"AccessKit adapter attached to HWND 0x{_hwnd.ToInt64():X}.");

            // The window was shown, focused and inspected long before this adapter existed, so
            // any screen reader already asked WM_GETOBJECT, got nothing, and cached that answer.
            // Nothing in UIA re-asks on its own, which is why the tree only appeared after an
            // alt-tab away and back, the one act that re-fires the focus chain. This synthesises
            // that nudge: a focus WinEvent on the client object makes a screen reader re-query
            // the window it believes it already knows, and the query now reaches the adapter.
            // Only when the game is actually foreground; announcing focus for a background
            // window would yank the reader's attention to a window the user is not in.
            if (GetForegroundWindow() == _hwnd)
            {
                NotifyWinEvent(EVENT_OBJECT_FOCUS, _hwnd, OBJID_CLIENT, CHILDID_SELF);
            }
            return true;
        }

        /// <summary>
        /// Publish a snapshot. Cheap in the common case: if nothing changed since
        /// the previous frame we do not cross FFI at all, and if no assistive
        /// technology is listening AccessKit never calls the factory.
        ///
        /// The snapshot must not be mutated after this returns; A11yRuntime
        /// double-buffers for exactly that reason.
        /// </summary>
        public void Push(AccessSnapshot snapshot)
        {
            if (!IsRunning || snapshot == null) return;
            if (!_differ.Prepare(snapshot)) return;

            var events = AK.accesskit_windows_adapter_update_if_active(
                _adapter, _updateFactoryKeepAlive, IntPtr.Zero);
            if (events != IntPtr.Zero)
                AK.accesskit_windows_queued_events_raise(events);
        }

        /// <summary>
        /// Answers the messages other processes have SENT to this thread's windows now, instead
        /// of at Unity's next message pump, which is once a frame. A screen reader sends several
        /// in a row when focus changes (WM_GETOBJECT to find the provider, the window's MSAA
        /// object, the walk up to the desktop), each waiting for a pump: four of them took four
        /// frames. Posted messages, the game's input among them, stay in the queue untouched.
        /// Main thread only, between tree updates.
        /// </summary>
        public void PumpSentMessages()
        {
            if (!IsRunning) return;
            MSG msg;
            PeekMessage(out msg, IntPtr.Zero, 0, 0, PM_NOREMOVE | PM_QS_SENDMESSAGE);
        }

        // ---- Closing the window ------------------------------------------------

        /// <summary>
        /// Alt+F4 and the close button reach the game as WM_CLOSE, and a Mono game shuts down
        /// inside that message, runtime and all. Our window procedure is still on the stack
        /// then, waiting for the message to come back to code that is gone, and the game crashes
        /// on its way out. So hand the window back first, and let the message come round again
        /// with none of our code below it.
        ///
        /// False when another hook sits on top of ours, an overlay for example: that one cannot be
        /// taken off here. The message then ends here, and <see cref="CloseAsked"/> is set.
        /// </summary>
        private bool StepAside(IntPtr hWnd, IntPtr wParam, IntPtr lParam)
        {
            if (_steppedAside || _prevWndProc == IntPtr.Zero || IntPtr.Size != 8) return false;
            if (GetWindowLongPtr64(hWnd, GWLP_WNDPROC) != _ownWndProc) return false;
            SetWindowProc(hWnd, _prevWndProc);
            if (!PostMessage(hWnd, WM_CLOSE, wParam, lParam))
            {
                SetWindowProc(hWnd, _ownWndProc);
                return false;
            }
            _steppedAside = true;
            return true;
        }

        /// <summary>
        /// Still running after a WM_CLOSE: the game said no (a "save first?" question, say). Take
        /// the window again, once the message has been handled. The adapter was there all along,
        /// so the screen reader keeps its tree. Call every frame.
        /// </summary>
        public void StepBack()
        {
            if (!_steppedAside || !IsRunning) return;
            MSG msg;
            if (PeekMessage(out msg, _hwnd, WM_CLOSE, WM_CLOSE, PM_NOREMOVE)) return;
            _steppedAside = false;
            if (IsWindow(_hwnd)) _prevWndProc = SetWindowProc(_hwnd, _ownWndProc);
        }

        public bool TryDequeueAction(out PendingAction action)
        {
            lock (_actionLock)
            {
                if (_actions.Count == 0) { action = default(PendingAction); return false; }
                action = _actions.Dequeue();
                return true;
            }
        }

        // ---- Native callbacks ------------------------------------------------

        private static IntPtr OnActivation(IntPtr userdata)
        {
            // An assistive technology just connected and has nothing, so it needs
            // the whole tree regardless of what changed.
            var self = _instance;
            if (self == null) return IntPtr.Zero;
            self.Activations++;
            try
            {
                self._differ.Reset();
                return self._differ.Materialize(forceFull: true);
            }
            catch (Exception ex)
            {
                self.Log("Activation handler threw: " + ex);
                // Returning null is a contract violation, so fall back to the
                // degenerate-but-valid tree rather than aborting the process.
                return self._differ.Materialize(forceFull: true);
            }
        }

        private static IntPtr OnUpdateFactory(IntPtr userdata)
        {
            var self = _instance;
            if (self == null) return IntPtr.Zero;
            self.UpdateFactoryCalls++;
            try
            {
                var update = self._differ.Materialize(forceFull: false);
                return update;
            }
            catch (Exception ex)
            {
                self.Log("Update factory threw: " + ex);
                return self._differ.Materialize(forceFull: true);
            }
        }

        private static void OnAction(IntPtr request, IntPtr userdata)
        {
            var self = _instance;
            try
            {
                if (self == null || request == IntPtr.Zero) return;

                byte action = Marshal.ReadByte(request, AK.ActionRequestLayout.Action);
                ulong target = unchecked((ulong)Marshal.ReadInt64(request, AK.ActionRequestLayout.TargetNode));

                var pending = new PendingAction
                {
                    Action = (AccessAction)action,
                    TargetNode = target,
                };

                bool hasData = Marshal.ReadByte(request, AK.ActionRequestLayout.DataHasValue) != 0;
                if (hasData)
                {
                    byte tag = Marshal.ReadByte(request, AK.ActionRequestLayout.DataTag);
                    if (tag == AK.ActionRequestLayout.TagNumericValue)
                    {
                        long bits = Marshal.ReadInt64(request, AK.ActionRequestLayout.DataPayload);
                        pending.NumericValue = BitConverter.Int64BitsToDouble(bits);
                        pending.HasNumericValue = true;
                    }
                    else if (tag == AK.ActionRequestLayout.TagValue)
                    {
                        var strPtr = Marshal.ReadIntPtr(request, AK.ActionRequestLayout.DataPayload);
                        pending.StringValue = AK.ReadUtf8(strPtr);
                    }
                }

                lock (self._actionLock) { self._actions.Enqueue(pending); }
            }
            catch (Exception ex)
            {
                self?.Log("Action handler threw: " + ex);
            }
            finally
            {
                // Ownership transferred to us; freeing is mandatory.
                if (request != IntPtr.Zero) AK.accesskit_action_request_free(request);
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            // Read before anything else: WM_DESTROY detaches, which clears the field, and the
            // message still has to reach the original procedure afterwards. Forwarding to a null
            // procedure is what this used to do on exit.
            IntPtr prev = _prevWndProc;
            WndProcMessages++;
            try
            {
                if (msg == WM_GETOBJECT && _adapter != IntPtr.Zero)
                {
                    WmGetObject++;
                    var res = AK.accesskit_windows_adapter_handle_wm_getobject(
                        _adapter, wParam, lParam, _activationKeepAlive, IntPtr.Zero);
                    LastGetObjectOutcome = res.HasValue
                        ? "handled, lresult=0x" + res.Value.ToInt64().ToString("X")
                        : "declined (lParam=0x" + lParam.ToInt64().ToString("X") + ")";
                    if (res.HasValue) return res.Value;
                }
                else if (msg == WM_ACTIVATE && _adapter != IntPtr.Zero)
                {
                    bool focused = (wParam.ToInt64() & 0xFFFF) != 0;
                    var events = AK.accesskit_windows_adapter_update_window_focus_state(_adapter, focused);
                    if (events != IntPtr.Zero) AK.accesskit_windows_queued_events_raise(events);
                }
                else if (msg == WM_CLOSE)
                {
                    if (!StepAside(hWnd, wParam, lParam)) CloseAsked = true;
                    return IntPtr.Zero;
                }
                else if (msg == WM_DESTROY)
                {
                    Detach();
                }
            }
            catch (Exception ex)
            {
                // An exception escaping a WndProc is undefined behaviour, so this
                // catch is load bearing rather than defensive style.
                Log("WndProc threw: " + ex);
            }

            return prev != IntPtr.Zero
                ? CallWindowProc(prev, hWnd, msg, wParam, lParam)
                : DefWindowProc(hWnd, msg, wParam, lParam);
        }

        // ---- Window discovery -------------------------------------------------

        private static IntPtr FindGameWindow()
        {
            // GetActiveWindow returns a handle only when called on the thread that
            // owns the window. From Unity's main thread that is exactly right.
            var h = GetActiveWindow();
            if (h != IntPtr.Zero && IsWindow(h) && IsUnityWindow(h)) return h;

            // Not active yet (still loading, or the user is in another window). The player
            // window is the one with Unity's class; mod loaders can own other windows in the
            // process (a console, a splash screen), so "first visible window" is a last resort.
            h = FindOwnWindow(requireUnityClass: true);
            if (h != IntPtr.Zero) return h;

            h = GetForegroundWindow();
            if (h != IntPtr.Zero && BelongsToThisProcess(h)) return h;

            return FindOwnWindow(requireUnityClass: false);
        }

        private static IntPtr FindOwnWindow(bool requireUnityClass)
        {
            IntPtr found = IntPtr.Zero;
            // Held in a local so the delegate cannot be collected mid-enumeration.
            EnumWindowsProc callback = (hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd) || !BelongsToThisProcess(hWnd)) return true;
                if (requireUnityClass && !IsUnityWindow(hWnd)) return true;
                found = hWnd;
                return false;
            };
            EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);
            return found;
        }

        private static bool IsUnityWindow(IntPtr hWnd)
        {
            var name = new System.Text.StringBuilder(64);
            return GetClassName(hWnd, name, name.Capacity) > 0 && name.ToString() == UnityWindowClass;
        }

        private static bool BelongsToThisProcess(IntPtr hWnd)
        {
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            return pid == _ownPid;
        }

        private static IntPtr SetWindowProc(IntPtr hWnd, IntPtr proc)
        {
            return IntPtr.Size == 8
                ? SetWindowLongPtr64(hWnd, GWLP_WNDPROC, proc)
                : new IntPtr(SetWindowLong32(hWnd, GWLP_WNDPROC, proc.ToInt32()));
        }

        private void Detach()
        {
            if (_prevWndProc != IntPtr.Zero && !_steppedAside && _hwnd != IntPtr.Zero && IsWindow(_hwnd))
            {
                SetWindowProc(_hwnd, _prevWndProc);
            }
            _prevWndProc = IntPtr.Zero;
            _steppedAside = false;

            if (_adapter != IntPtr.Zero)
            {
                AK.accesskit_windows_adapter_free(_adapter);
                _adapter = IntPtr.Zero;
            }
            IsRunning = false;
        }

        public void Dispose()
        {
            Detach();
            if (_instance == this) _instance = null;
        }
    }
}
