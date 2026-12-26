# Changelog

## 0.4.0

### New

- `UGuiSource` puts the text and caret of `InputField` and `TMP_InputField` in the
  tree, one run per line, so the screen reader reads letters, words, lines,
  selections and deletions by itself. A password is published as its mask
  characters.
- `AccessText` does the same work for your own sources. It splits a text into lines,
  fills a `TextRun` and finds the line the caret is on.
- An open dropdown in `UGuiSource` is a list box after its dropdown, with an item per
  option. The options used to read as check boxes, along with the list's scroll bar
  and the invisible button Unity puts behind it. A screen reader can also close
  the list.
- `AccessNode.RowIndex` and `ColumnIndex` read as "row 2, column 3". `UGuiSource`
  fills them in for a `GridLayoutGroup`, and `AccessNode.CellFormat` has the wording.

### Changed

- The input node of a text box has no `Value` any more. The text is in its runs.
- `UGuiSource.FirstGroupId` is a different number, and the last few ids before
  `ulong.MaxValue` are reserved for announcements.

### Fixed

| Bug | Fix |
|---|---|
| The game crashed when a screen reader looked at a `TextRun` with no text. The empty value was left out, and AccessKit unwraps it. | A `TextRun` always gets a value. |
| The game crashed when the caret was in a `TextRun` that is not in the tree or belongs to another control. | The caret is left out, and the log says which node it was. |
| Mono games crashed when closed with Alt+F4 or the close button. Unity shuts down inside `WM_CLOSE`, with the bridge's window procedure still on the stack. | The bridge gives the window back and posts the message again. If the game refuses to close, it takes the window back. With another hook on top, such as an overlay, the runtime quits the game from its next `Tick`. |
| Up and Down could be silent in a text box with several lines. The change check looked at half of the caret's node id. | It looks at all of it. |
| The caret was sent a frame late when the game's input ran after the runtime. In a slow game NVDA then read the wrong letter. | `FlushFocus` sends the caret too. At about 8 frames a second NVDA can still read the wrong letter, because it waits only about 100 ms. |
| The name of a group was skipped when one menu replaced another with as many groups, because they shared ids. | A group keeps its id while it is on screen, and a new one gets a new id. |
| Dropdowns always read as collapsed. | They say whether the list is open. |
| A screen reader could not put text into a `TMP_InputField`, but could into a read-only or disabled `InputField`. | Both kinds take text, unless they are read-only, disabled or for a password. |
| Of two announcements in the same moment, only the second was read. | The last four each have a node of their own. |
| A placeholder was read after the text of a box that had some. | Only an empty box reads its placeholder. |
| `NavigationController` moved to another control on Left, Right, Home and End in a text box. | They move the caret. In a box with many lines Up, Down and Enter belong to the box too, except Up on the first line and Down on the last. |

Tested on Mono with NVDA. For IL2CPP these changes have only been compiled, against
stand-ins for the assemblies a mod loader generates.

## 0.3.0

UnityA11y now lives in its own repository. LethalAccess and Super Auto Pets
Accessibility take it as a git submodule.

### New

- **BepInEx 6 on IL2CPP games.** `il2cpp/UnityA11y.Il2Cpp.csproj` takes
  `-p:Loader=BepInEx` (default `MelonLoader`), which builds against
  `BepInEx\interop` and `BepInEx\core` and defines `BEPINEX`. With `BEPINEX`
  defined, `UGuiSource` uses BepInEx's unprefixed `TMPro` namespace instead of
  MelonLoader's `Il2CppTMPro`. `BepInEx6Entry.cs.template` is a ready entry
  point: a `BasePlugin` that resolves `accesskit.dll` beside the plugin and
  drives the runtime from an injected MonoBehaviour. Tried on Super Auto Pets
  with BepInEx 6.0.0-be.788 (Unity 6000.3).

- **Provider mode.** `A11yRuntime.Create(IFocusOwner, suppressor, registerUGuiSource)`
  publishes the tree and leaves navigation to the host: nothing is suppressed
  and no keys are polled. `ExternalFocusOwner` reports the host's focus and
  passes the screen reader's focus requests back.
- **`EventSystemFocusOwner`.** Provider-mode focus for hosts whose navigation
  moves the uGUI selection. Node ids follow `UGuiSource.StableId`.
- **IL2CPP flavor.** `il2cpp/UnityA11y.Il2Cpp.csproj` builds the same sources
  with `IL2CPP` defined against MelonLoader's interop assemblies; a mod can also
  compile them into its own assembly. Tested on Super Auto Pets with MelonLoader
  0.7.3 and Unity 6000.3.
  - `Compat`: `As<T>` / `Is<T>` use `TryCast` under IL2CPP, where `as` checks
    only the wrapper type and turned every control into a plain button.
    `GetWorldCorners` goes through `Il2CppStructArray`, and `AllSelectables()`
    through `AllSelectablesNoAlloc` into a reused buffer (the array property
    cast to `Selectable[]` gave null, so no controls at all).
  - `A11yRuntime` is a plain class under IL2CPP. The host calls `Tick()` every
    frame and `Dispose()` on quit. The Mono flavor stays a MonoBehaviour.
  - `A11yLabels` holds label and description overrides keyed by GameObject.
    The `A11yLabel` component is Mono only.
  - The change signature and the focused-node refresh run at 4 Hz and 10 Hz
    under IL2CPP, since every interop call allocates.
- **Text fields as a UIA TextPattern.** The input node plus one TextRun child
  holding the characters, with the caret or selection on the input node.
- **`A11yLog.Sink`** for library log lines, replacing `UnityEngine.Debug`, which
  crashes IL2CPP when called from the UIA thread.
- **`native/accesskit.dll`** (accesskit-c 0.22.3) ships in the repository.
- **Diagnostics.** Bridge counters for window messages, `WM_GETOBJECT`,
  activations and updates, and a log line for every published focus change.

### Faster focus

- `A11yRuntime.FlushFocus()` publishes a focus move made after this frame's `Tick`
  in the same frame. The Mono runtime calls it from `LateUpdate`; IL2CPP hosts call
  it from their late update (the README and the BepInEx 6 template show how).
  Before, a host that moved the selection in its own Update was published a frame
  later.
- Focus on a control the tree does not have yet (a new screen) rebuilds at once,
  instead of waiting for the source's next change check, which is a quarter second
  under IL2CPP.
- `A11yRuntime.PumpWindowMessages` (on by default) answers messages other processes
  have sent to the game window at the start of `Tick` and the end of `FlushFocus`,
  not only when Unity reads its queue once a frame. NVDA asks the window for its
  UIA root and MSAA object on each focus change; on Super Auto Pets at 60 fps the
  window round-trip went from 67 ms to 27 ms and key-to-focus-event from 42 ms to
  30 ms. Only sent messages are handled (`PeekMessage` with
  `PM_NOREMOVE | PM_QS_SENDMESSAGE`); the game's input queue is untouched.
- README: why the game's frame rate decides how fast NVDA speaks, measured on Super
  Auto Pets.

### Fixed

| Bug | Fix |
|---|---|
| `PositionInSet` was one too high. AccessKit's position is 0-based and its Windows adapter adds one, so NVDA dropped "n of m" on the last control of every section. | Converted at the FFI boundary. |
| No "of m" on screens without groups. The Windows adapter reads SizeOfSet from the container, never the item. | The screen node, or the flattened group's root in `UGuiSource`, carries the set size. |
| Sliders published no value. | NumericValue with min, max and step from the Slider. |
| NVDA needed an alt-tab before it saw the tree: it asked the window before the adapter attached and kept the "no provider" answer. | After attaching, the bridge raises `EVENT_OBJECT_FOCUS` while the game window is in the foreground. |
| `WM_DESTROY` cleared the saved window procedure and then forwarded to it, as `CallWindowProc(0, ...)`. | Forward from a local copy, or to `DefWindowProc`. |
| The bridge took the active or first visible window of the process, which can be a splash or console window. | Prefers the window with class `UnityWndClass`. |
| TextMesh Pro's zero-width characters (U+200B, U+200C, U+200D, U+2060, U+FEFF) reached labels and values. | Stripped. |
| TextMesh Pro sprite tags were stripped with the rest, so "Give +2<sprite name=Attack>" read "Give +2". | A sprite reads as its name, split at capitals, unless the next word already says it (`UGuiSource.SpritesAsWords`). Hosts map names that are not words through `UGuiSource.SpriteText` ("ArrowRight" to ":"). |
| A `<br>` tag joined the words around it ("perk.<br>Before" read "perk.Before"). | Read as a space. |
| A scroll bar with no text took its label from its sibling, the viewport it scrolls, so it was named after the list's first row; with nothing there, after its object name ("Scrollbar Vertical"), repeating the role. | Scroll bars use their object name without the role words, or their orientation ("Vertical"). |

## 0.2.0: bug fixes and correctness

### Behaviour changes

- **Incremental tree updates.** New `TreeDiffer` sends only changed nodes for
  content-only changes, and the whole tree whenever the structure changes.
  Frames with no change do not cross FFI at all. Rationale and the panic-safety
  invariants are in the README.
- **Per-frame refresh of the focused node.** `IUiSource.TryRefreshNode` pulls
  the focused control's current values every frame without rebuilding the tree.
  Previously a slider only updated on the 0.5 s poll, so dragging it announced
  stale values.
- **Live-region announcements.** `A11yRuntime.Announce(message, assertive)` for
  text not attached to the focused control.
- **Container grouping.** The uGUI scanner now emits a `Group` node per Canvas
  (skipped when there is only one), so NVDA announces context on entry and
  "n of m" is scoped to the group rather than the whole screen.

### Bugs fixed

| Severity | Bug |
|---|---|
| **Crash** | The announcer node could be added before any root existed, orphaning it. An orphaned node in a `TreeUpdate` panics `accesskit_consumer`, which aborts the process. Now guarded. |
| **Crash** | Focus could point at a node absent from the tree, which also panics. `TreeDiffer.ResolveFocus` now falls back to the root. |
| **Crash** | The `EnumWindows` callback delegate was created inline and could be collected mid-enumeration. Now held in a local with `GC.KeepAlive`. |
| **Compat** | `Selectable.allSelectablesArray` only exists from Unity 2019.3. Older games throw `MissingMethodException`. Resolved once by reflection with a fallback to `allSelectables`. |
| **Compat** | `ConcurrentQueue` is absent from the .NET 3.5 Mono profile older Unity games use. Replaced with `Queue` behind a lock. |
| **Correctness** | Group node ids started at 2, colliding with the reserved announcer id. Groups now start at 16. |
| **Correctness** | `RectTransformUtility.WorldToScreenPoint` was always passed a null camera, which is only right for Screen Space - Overlay canvases. Now uses the canvas camera for other render modes. |
| **Correctness** | A `CanvasGroup` with `interactable = false` hid its controls entirely. A greyed-out panel should be announced as unavailable, not vanish. Now maps to `Disabled`, and `ignoreParentGroups` is honoured. |
| **Correctness** | `SizeOfSet` was set only on items. AccessKit documents it as a container property while NVDA reads it from the item, so it is now set on both. |
| **Correctness** | Reading order sort had no tie-break, so `List.Sort` being unstable made the order flicker between frames. |
| **Correctness** | `SetWindowLongPtr` returns 0 both on failure and when the previous value was legitimately 0. `SetLastError(0)` is now called first. |
| **Correctness** | Two identical consecutive `Announce` calls produced the same content hash and were silently dropped. Now alternates a trailing space, which is never spoken. |
| **Robustness** | One malformed control could throw and take down the whole tree build. Node construction is now per-control try/catch. |
| **Robustness** | Action-request payload data (`SetValue` numeric and string) was never parsed. Offsets were measured by compiling `accesskit.h` and printing `offsetof` rather than hand-computing alignment. |
| **Robustness** | `Activate` only tried `ISubmitHandler`. Falls back to `pointerClickHandler` for games that only wire up clicks. |
| **Perf** | `NavigationController.PollKey` allocated a `KeyCode[]` every frame. Now cached. |
| **Perf** | `Process.GetCurrentProcess()` was called per window during enumeration. PID is cached at startup. |
| **Perf** | Node bounds are quantised to whole pixels in the content hash, so sub-pixel jitter from animated layouts no longer resends every node every frame. |
| **API** | `LastUpdateNodeCount` / `LastUpdateWasFull` were declared but never assigned. Now wired to the differ. |
| **Cleanup** | String marshalling used out-parameter argument-evaluation ordering that was correct but far too subtle. Replaced with explicit `SetLabel` / `SetValue` helpers. |
| **Cleanup** | TMP dropdown increment/decrement was unreachable through the reflection shim. Added `TmpSupport.TryNudge`. |
| **Cleanup** | TMP password fields leaked their contents into `Value`. Now suppressed, matching the legacy `InputField` path. |

## 0.1.0

Initial base: AccessKit P/Invoke, WndProc subclassing adapter, uGUI scanner,
EventSystem navigation takeover, BepInEx entry point.
