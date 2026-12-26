using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using UnityA11y.Core;
#if IL2CPP && !BEPINEX
// MelonLoader's generator prefixes every non-Unity namespace with Il2Cpp. BepInEx 6 keeps
// the game's own namespaces (TMPro), so its build defines BEPINEX and needs no alias.
using TMPro = Il2CppTMPro;
#endif

namespace UnityA11y.Unity
{
    /// <summary>
    /// Zero-configuration fallback source. Walks the active Canvases and turns
    /// uGUI Selectables into accessible nodes. Enough to make a large share of
    /// Unity games navigable with no game-specific code, and a useful base class
    /// for games that need refinement.
    ///
    /// Games with bespoke UI should implement IUiSource directly and register at
    /// a higher priority.
    /// </summary>
    public class UGuiSource : IUiSource
    {
        public virtual string Name => "uGUI";
        public virtual int Priority => 0;

        protected const ulong RootId = 1;
        // A control's id is its instance id, 32 bits. Above those: the lines of an edit box (line
        // number, then the box), then the open list of a dropdown, then the groups.
        private const int LineShift = 32;
        private const ulong FirstListId = 1UL << 61;
        protected const ulong FirstGroupId = 1UL << 62;

        private readonly List<ulong> _focusRing = new List<ulong>();
        private readonly Dictionary<ulong, Selectable> _selectableById = new Dictionary<ulong, Selectable>();
        private readonly Dictionary<ulong, int> _setSizeById = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, int> _setIndexById = new Dictionary<ulong, int>();
        private readonly List<Selectable> _scratch = new List<Selectable>();
        private readonly List<string> _lines = new List<string>();
        private readonly Dictionary<ulong, TextBoxState> _boxes = new Dictionary<ulong, TextBoxState>();
        private readonly Dictionary<ulong, int> _lineCounts = new Dictionary<ulong, int>();
        private readonly Dictionary<ulong, KeyValuePair<int, int>> _cells = new Dictionary<ulong, KeyValuePair<int, int>>();
        private Dictionary<KeyValuePair<object, string>, ulong> _groupIds = new Dictionary<KeyValuePair<object, string>, ulong>();
        private ulong _nextGroupId = FirstGroupId;
        private ulong _typing;

        private int _lastSignature;
        private bool _dirty = true;
        private float _nextSignatureAt;
        private int _refreshFrame = -1;
        private bool _refreshAllowed;
        private float _nextRefreshAt;

        /// <summary>
        /// Seconds between structural checks. Every check walks every Selectable, which under
        /// IL2CPP crosses into native code and allocates a wrapper per control, so IL2CPP builds
        /// check four times a second instead of every frame. <see cref="Invalidate"/> still
        /// forces the next check.
        /// </summary>
        public float SignatureInterval =
#if IL2CPP
            0.25f;
#else
            0f;
#endif

        /// <summary>
        /// Seconds between refreshes of the focused control's values. Zero refreshes every frame.
        /// IL2CPP builds refresh ten times a second, for the same reason as SignatureInterval.
        /// </summary>
        public float RefreshInterval =
#if IL2CPP
            0.1f;
#else
            0f;
#endif

        public IReadOnlyList<ulong> FocusRing => _focusRing;

        public virtual bool IsActive => EventSystem.current != null;

        /// <summary>
        /// Structural dirty check only. Value changes are handled by
        /// TryRefreshNode, which is O(1) instead of O(controls).
        /// </summary>
        public virtual bool IsDirty
        {
            get
            {
                if (_dirty || LinesChanged()) return true;
                float now = Time.unscaledTime;
                if (now < _nextSignatureAt) return false;
                _nextSignatureAt = now + SignatureInterval;
                int sig = ComputeSignature();
                if (sig != _lastSignature) { _lastSignature = sig; return true; }
                return false;
            }
        }

        public void Invalidate()
        {
            _dirty = true;
            _nextSignatureAt = 0f;
        }

        protected virtual int ComputeSignature()
        {
            unchecked
            {
                int hash = 17;
                var all = Compat.AllSelectables();
                for (int i = 0; i < all.Count; i++)
                {
                    var s = all[i];
                    if (s == null) continue;
                    hash = hash * 31 + s.GetInstanceID();
                    hash = hash * 31 + (s.IsInteractable() ? 1 : 0);
                    hash = hash * 31 + (s.gameObject.activeInHierarchy ? 1 : 0);
                }
                return hash;
            }
        }

        // ---- Tree construction ------------------------------------------------

        public virtual void BuildSnapshot(AccessSnapshot into)
        {
            _dirty = false;
            into.Clear();
            _focusRing.Clear();
            _selectableById.Clear();
            _setSizeById.Clear();
            _setIndexById.Clear();
            _boxes.Clear();
            _lineCounts.Clear();

            var root = new AccessNode(RootId, AccessRole.Window)
            {
                Label = Application.productName,
                Focusable = false,
            };
            into.Add(root);
            into.RootId = RootId;

            CollectSelectables(_scratch);
            var options = TakeListOptions(_scratch);
            SortInReadingOrder(_scratch);
            FindCells(_scratch);

            // Bucket by group key, preserving reading order within each group.
            var groupOrder = new List<object>();
            var groups = new Dictionary<object, List<Selectable>>();
            for (int i = 0; i < _scratch.Count; i++)
            {
                var sel = _scratch[i];
                object key = GroupKeyFor(sel) ?? this;
                object identity = KeyIdentity(key);
                List<Selectable> bucket;
                if (!groups.TryGetValue(identity, out bucket))
                {
                    bucket = new List<Selectable>();
                    groups[identity] = bucket;
                    groupOrder.Add(key);
                }
                bucket.Add(sel);
            }

            // A single group adds a container announcement with no information in
            // it, so flatten in that case and parent controls straight to the root.
            bool useGroups = groupOrder.Count > 1;
            var groupIds = new Dictionary<KeyValuePair<object, string>, ulong>();

            // Flattened: the root is the controls' container, and AccessKit answers UIA
            // SizeOfSet from the container, so it has to carry the count or every control
            // reads as "n of 0".
            if (!useGroups && groupOrder.Count == 1) root.SizeOfSet = groups[KeyIdentity(groupOrder[0])].Count;

            for (int g = 0; g < groupOrder.Count; g++)
            {
                var key = groupOrder[g];
                var bucket = groups[KeyIdentity(key)];
                AccessNode parent = root;

                if (useGroups)
                {
                    string label = GroupLabelFor(key);
                    var groupNode = new AccessNode(GroupId(key, label, groupIds), AccessRole.Group)
                    {
                        Label = label,
                        Focusable = false,
                        SizeOfSet = bucket.Count,
                    };
                    into.Add(groupNode);
                    root.Children.Add(groupNode.Id);
                    parent = groupNode;
                }

                for (int i = 0; i < bucket.Count; i++)
                {
                    var node = AddControl(into, parent, bucket[i], i + 1, bucket.Count);
                    List<Selectable> choices;
                    if (node == null || !options.TryGetValue(node.Id, out choices)) continue;

                    var list = new AccessNode(FirstListId + node.Id, AccessRole.ListBox)
                    {
                        Label = node.Label,
                        Focusable = false,
                        SizeOfSet = choices.Count,
                    };
                    into.Add(list);
                    parent.Children.Add(list.Id);
                    for (int c = 0; c < choices.Count; c++)
                        AddControl(into, list, choices[c], c + 1, choices.Count);
                }
            }
            _groupIds = groupIds;

            if (into.FocusId == 0 || !into.Contains(into.FocusId))
                into.FocusId = _focusRing.Count > 0 ? _focusRing[0] : RootId;
        }

        private AccessNode AddControl(AccessSnapshot into, AccessNode parent, Selectable sel, int index, int total)
        {
            AccessNode node;
            try
            {
                node = BuildNodeFor(sel, index, total);
            }
            catch (Exception)
            {
                // One malformed control must not take down the whole tree.
                return null;
            }
            if (node == null || into.Contains(node.Id)) return null;

            into.Add(node);
            parent.Children.Add(node.Id);
            _selectableById[node.Id] = sel;
            _setIndexById[node.Id] = index;
            _setSizeById[node.Id] = total;
            if (node.Focusable && !node.Disabled) _focusRing.Add(node.Id);
            AddLines(into, node, sel);
            return node;
        }

        /// <summary>
        /// A group keeps its id for as long as it is on screen under the same name. Another menu
        /// gets another id, also when it has just as many groups: NVDA reads a group's name only
        /// when its id was not around the focus before.
        /// </summary>
        private ulong GroupId(object key, string label, Dictionary<KeyValuePair<object, string>, ulong> seen)
        {
            var group = new KeyValuePair<object, string>(KeyIdentity(key), label);
            ulong id;
            if (!_groupIds.TryGetValue(group, out id)) id = _nextGroupId++;
            seen[group] = id;
            return id;
        }

        // ---- Edit boxes ---------------------------------------------------------

        private static ulong LineId(ulong box, int line) => ((ulong)(line + 1) << LineShift) + box;

        /// <summary>
        /// The text of an edit box goes below it, a run per line. With the caret on the box itself
        /// that makes a UIA TextPattern, and the screen reader then reads letters, words, lines
        /// and selections the way it does everywhere else.
        /// </summary>
        private void AddLines(AccessSnapshot into, AccessNode node, Selectable sel)
        {
            TextBoxState box;
            if (!_boxes.TryGetValue(node.Id, out box)) return;
            AccessText.Lines(box.Text, _lines);
            _lineCounts[node.Id] = _lines.Count;
            for (int i = 0; i < _lines.Count; i++)
            {
                var run = new AccessNode();
                AccessText.FillRun(run, LineId(node.Id, i), _lines[i]);
                into.Add(run);
                node.Children.Add(run.Id);
                _selectableById[run.Id] = sel;
            }
        }

        private void PlaceCaret(AccessNode node, TextBoxState box)
        {
            AccessText.Lines(box.Text, _lines);
            int line, character;
            node.HasTextSelection = true;
            AccessText.Locate(_lines, box.Anchor, out line, out character);
            node.SelectionAnchorNode = LineId(node.Id, line);
            node.SelectionAnchorIndex = character;
            AccessText.Locate(_lines, box.Caret, out line, out character);
            node.SelectionFocusNode = LineId(node.Id, line);
            node.SelectionFocusIndex = character;
        }

        /// <summary>The box the player is in has more or fewer lines than the tree.</summary>
        private bool LinesChanged()
        {
            int count;
            TextBoxState box;
            Selectable sel;
            return _typing != 0 && _lineCounts.TryGetValue(_typing, out count) &&
                   _selectableById.TryGetValue(_typing, out sel) && sel != null &&
                   TextBoxes.TryRead(sel, out box) && AccessText.CountLines(box.Text) != count;
        }

        // ---- Lists of a dropdown -----------------------------------------------

        /// <summary>
        /// Takes the options of open dropdowns out of the list of controls, by the id of their
        /// dropdown. They are toggles to Unity, and read as check boxes after everything else on
        /// screen. The scroll bar beside them and the invisible button behind them have no use
        /// here, and neither has a list that was closed and is still fading out.
        /// </summary>
        private static Dictionary<ulong, List<Selectable>> TakeListOptions(List<Selectable> controls)
        {
            var options = new Dictionary<ulong, List<Selectable>>();
            Dictionary<int, ulong> owners = null;
            for (int i = 0; i < controls.Count; i++)
            {
                DropListState state;
                if (!DropLists.TryGet(controls[i], out state) || state.List == null) continue;
                if (owners == null) owners = new Dictionary<int, ulong>();
                owners[state.List.GetInstanceID()] = state.Open ? StableId(controls[i].gameObject) : 0;
                if (state.Blocker != null) owners[state.Blocker.GetInstanceID()] = 0;
            }
            if (owners == null) return options;

            for (int i = controls.Count - 1; i >= 0; i--)
            {
                var sel = controls[i];
                ulong owner = 0;
                bool inList = false;
                for (var t = sel.transform; t != null && !inList; t = t.parent)
                    inList = owners.TryGetValue(t.gameObject.GetInstanceID(), out owner);
                if (!inList) continue;
                controls.RemoveAt(i);
                if (owner == 0 || !DropLists.IsOption(sel)) continue;
                List<Selectable> into;
                if (!options.TryGetValue(owner, out into)) options[owner] = into = new List<Selectable>();
                into.Add(sel);
            }
            foreach (var pair in options)
                pair.Value.Sort((a, b) => a.transform.GetSiblingIndex().CompareTo(b.transform.GetSiblingIndex()));
            return options;
        }

        // ---- Grids -------------------------------------------------------------

        /// <summary>
        /// Row and column of every control in a GridLayoutGroup, read off the screen, so the
        /// grid's corner, axis and wrapping are already in it. One row or one column is a list,
        /// and "n of m" says enough there.
        /// </summary>
        protected virtual void FindCells(List<Selectable> controls)
        {
            _cells.Clear();
            var seen = new Dictionary<int, Dictionary<int, KeyValuePair<int, int>>>();
            for (int i = 0; i < controls.Count; i++)
            {
                // The control is the cell, or sits a little way inside it.
                var cell = controls[i].transform;
                for (int up = 0; up < 3 && cell.parent != null; up++, cell = cell.parent)
                {
                    var grid = cell.parent.GetComponent<GridLayoutGroup>();
                    if (grid == null) continue;
                    Dictionary<int, KeyValuePair<int, int>> places;
                    if (!seen.TryGetValue(grid.GetInstanceID(), out places))
                        seen[grid.GetInstanceID()] = places = PlacesIn(grid);
                    KeyValuePair<int, int> place;
                    if (places.TryGetValue(cell.GetInstanceID(), out place))
                        _cells[StableId(controls[i].gameObject)] = place;
                    break;
                }
            }
        }

        private static Dictionary<int, KeyValuePair<int, int>> PlacesIn(GridLayoutGroup grid)
        {
            var places = new Dictionary<int, KeyValuePair<int, int>>();
            var rows = new List<float>();
            var columns = new List<float>();
            var size = grid.cellSize;
            var parent = grid.transform;
            for (int i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                if (!child.gameObject.activeSelf) continue;
                Note(rows, -child.localPosition.y, size.y / 2f);
                Note(columns, child.localPosition.x, size.x / 2f);
            }
            if (rows.Count < 2 || columns.Count < 2) return places;
            rows.Sort();
            columns.Sort();
            for (int i = 0; i < parent.childCount; i++)
            {
                var child = parent.GetChild(i);
                if (!child.gameObject.activeSelf) continue;
                places[child.GetInstanceID()] = new KeyValuePair<int, int>(
                    Nearest(rows, -child.localPosition.y) + 1, Nearest(columns, child.localPosition.x) + 1);
            }
            return places;
        }

        private static void Note(List<float> known, float at, float tolerance)
        {
            for (int i = 0; i < known.Count; i++)
                if (Mathf.Abs(known[i] - at) <= tolerance) return;
            known.Add(at);
        }

        private static int Nearest(List<float> known, float at)
        {
            int best = 0;
            for (int i = 1; i < known.Count; i++)
                if (Mathf.Abs(known[i] - at) < Mathf.Abs(known[best] - at)) best = i;
            return best;
        }

        /// <summary>
        /// Two lookups of the same Canvas can hand back two different wrapper objects under
        /// IL2CPP, and those are not equal as dictionary keys, so every control would land in a
        /// group of its own. Unity objects are keyed by instance id instead.
        /// </summary>
        private static object KeyIdentity(object key)
        {
            var unityObject = key as UnityEngine.Object;
            return unityObject != null ? (object)unityObject.GetInstanceID() : key;
        }

        /// <summary>
        /// What counts as one group of related controls. Defaults to the Canvas,
        /// which separates screens in games that use one Canvas per menu. Override
        /// to group by panel, tab or whatever the game's structure actually is.
        /// </summary>
        protected virtual object GroupKeyFor(Selectable sel)
        {
            var canvas = sel.GetComponentInParent<Canvas>();
            return canvas != null ? canvas.rootCanvas : null;
        }

        protected virtual string GroupLabelFor(object key)
        {
            var canvas = Compat.As<Canvas>(key);
            return canvas != null ? Humanize(canvas.gameObject.name) : null;
        }

        protected virtual void CollectSelectables(List<Selectable> results)
        {
            results.Clear();
            var all = Compat.AllSelectables();
            for (int i = 0; i < all.Count; i++)
            {
                var s = all[i];
                if (s == null) continue;
                if (!s.gameObject.activeInHierarchy) continue;
                if (!IsVisible(s)) continue;
                results.Add(s);
            }
        }

        /// <summary>
        /// Filters out Selectables that exist but are not really on screen: zero
        /// alpha CanvasGroups, disabled Canvases, degenerate rects. Without this
        /// the user tabs into invisible controls belonging to closed menus, which
        /// is the most common complaint about naive uGUI scanners.
        ///
        /// Note that a non-interactable CanvasGroup is NOT treated as hidden. A
        /// greyed-out panel should be announced as unavailable, not disappear.
        /// </summary>
        protected virtual bool IsVisible(Selectable s)
        {
            var canvas = s.GetComponentInParent<Canvas>();
            if (canvas == null || !canvas.isActiveAndEnabled) return false;

            var t = s.transform;
            while (t != null)
            {
                var group = t.GetComponent<CanvasGroup>();
                if (group != null)
                {
                    // A dropdown's list fades in, and focus is on one of its options from the start.
                    if (group.alpha <= 0.01f && !DropLists.IsOption(s)) return false;
                    if (group.ignoreParentGroups) break;
                }
                t = t.parent;
            }

            var rt = Compat.As<RectTransform>(s.transform);
            if (rt != null && (rt.rect.width <= 0f || rt.rect.height <= 0f)) return false;

            return true;
        }

        protected virtual bool IsEffectivelyInteractable(Selectable s)
        {
            if (!s.IsInteractable()) return false;
            var t = s.transform;
            while (t != null)
            {
                var group = t.GetComponent<CanvasGroup>();
                if (group != null)
                {
                    if (!group.interactable) return false;
                    if (group.ignoreParentGroups) break;
                }
                t = t.parent;
            }
            return true;
        }

        /// <summary>
        /// Top-to-bottom, then left-to-right, in screen space. Rows are bucketed
        /// with a tolerance so a horizontal row of buttons is not interleaved by a
        /// few pixels of vertical jitter.
        /// </summary>
        protected virtual void SortInReadingOrder(List<Selectable> list)
        {
            const float rowTolerance = 12f;
            list.Sort((a, b) =>
            {
                Vector3 pa = a.transform.position, pb = b.transform.position;
                if (Mathf.Abs(pa.y - pb.y) > rowTolerance)
                    return pb.y.CompareTo(pa.y); // higher y first: Unity screen space is bottom-up
                int byX = pa.x.CompareTo(pb.x);
                if (byX != 0) return byX;
                // Deterministic tie-break, otherwise List.Sort is unstable and the
                // reading order flickers between frames.
                return a.GetInstanceID().CompareTo(b.GetInstanceID());
            });
        }

        protected virtual AccessNode BuildNodeFor(Selectable sel, int index, int total)
        {
            var node = new AccessNode(StableId(sel.gameObject), RoleFor(sel));
            PopulateNode(sel, node, index, total);
            return node;
        }

        /// <summary>
        /// Fills every mutable property. Shared by the full build and the cheap
        /// per-frame refresh so the two can never drift apart.
        /// </summary>
        protected virtual void PopulateNode(Selectable sel, AccessNode node, int index, int total)
        {
            string overLabel, overDescription;
            A11yLabels.TryGet(sel.gameObject, out overLabel, out overDescription);

            node.Role = RoleFor(sel);
            node.Label = ExtractLabel(sel);
            node.Description = !string.IsNullOrEmpty(overDescription) ? overDescription : null;
            node.Disabled = !IsEffectivelyInteractable(sel);
            node.PositionInSet = index;
            node.SizeOfSet = total;
            node.AddAction(AccessAction.Focus);
            KeyValuePair<int, int> cell;
            if (_cells.TryGetValue(node.Id, out cell))
            {
                node.RowIndex = cell.Key;
                node.ColumnIndex = cell.Value;
            }

            ApplyBounds(sel, node);

            var toggle = Compat.As<Toggle>(sel);
            if (toggle != null && node.Role == AccessRole.ListBoxOption)
            {
                // Only the current one says so. The rest would each read "not selected".
                node.Selected = toggle.isOn;
                node.AddAction(AccessAction.Click);
                return;
            }
            if (toggle != null)
            {
                node.Toggled = toggle.isOn ? Core.Toggled.True : Core.Toggled.False;
                // Radio buttons express state through selection in UIA as well as
                // through the toggle pattern; setting both keeps every AT happy.
                if (node.Role == AccessRole.RadioButton) node.Selected = toggle.isOn;
                node.AddAction(AccessAction.Click);
                return;
            }

            var slider = Compat.As<Slider>(sel);
            if (slider != null)
            {
                node.NumericValue = slider.value;
                node.MinNumericValue = slider.minValue;
                node.MaxNumericValue = slider.maxValue;
                node.NumericValueStep = slider.wholeNumbers
                    ? 1.0
                    : Math.Max((slider.maxValue - slider.minValue) / 100.0, 0.0001);
                node.Value = FormatSliderValue(slider);
                node.Orientation = slider.direction == Slider.Direction.BottomToTop ||
                                   slider.direction == Slider.Direction.TopToBottom
                    ? Core.Orientation.Vertical
                    : Core.Orientation.Horizontal;
                node.AddAction(AccessAction.Increment)
                    .AddAction(AccessAction.Decrement)
                    .AddAction(AccessAction.SetValue);
                return;
            }

            var scrollbar = Compat.As<Scrollbar>(sel);
            if (scrollbar != null)
            {
                node.NumericValue = scrollbar.value;
                node.MinNumericValue = 0;
                node.MaxNumericValue = 1;
                node.Orientation = scrollbar.direction == Scrollbar.Direction.BottomToTop ||
                                   scrollbar.direction == Scrollbar.Direction.TopToBottom
                    ? Core.Orientation.Vertical
                    : Core.Orientation.Horizontal;
                node.AddAction(AccessAction.Increment).AddAction(AccessAction.Decrement);
                return;
            }

            var dropdown = Compat.As<Dropdown>(sel);
            if (dropdown != null)
            {
                node.Value = dropdown.value >= 0 && dropdown.value < dropdown.options.Count
                    ? dropdown.options[dropdown.value].text
                    : null;
                node.Expanded = DropLists.IsOpen(sel);
                node.AddAction(AccessAction.Click)
                    .AddAction(AccessAction.Expand)
                    .AddAction(AccessAction.Collapse)
                    .AddAction(AccessAction.Increment)
                    .AddAction(AccessAction.Decrement);
                return;
            }

            TextBoxState box;
            if (TextBoxes.TryRead(sel, out box))
            {
                // No Value: the text is in the lines below, and with both the screen reader would
                // read the whole text again after every letter.
                _boxes[node.Id] = box;
                PlaceCaret(node, box);
                if (box.Text.Length == 0) node.Placeholder = PlaceholderOf(sel);
                if (!box.Password && !box.ReadOnly) node.AddAction(AccessAction.SetValue);
                return;
            }

            if (TmpSupport.TryDescribe(sel, node)) return;

            node.AddAction(AccessAction.Click);
        }

        protected virtual void ApplyBounds(Selectable sel, AccessNode node)
        {
            var rt = Compat.As<RectTransform>(sel.transform);
            if (rt == null) return;

            var canvas = sel.GetComponentInParent<Canvas>();
            // Screen Space - Overlay uses a null camera; every other render mode
            // needs the canvas camera or the coordinates are meaningless. Not ??:
            // a destroyed camera compares equal to null only through Unity's ==.
            Camera cam = null;
            if (canvas != null && canvas.renderMode != RenderMode.ScreenSpaceOverlay)
            {
                cam = canvas.worldCamera;
                if (cam == null) cam = Camera.main;
            }

            Vector3 bottomLeft, topRight;
            Compat.GetWorldCorners(rt, out bottomLeft, out topRight);
            var min = RectTransformUtility.WorldToScreenPoint(cam, bottomLeft);
            var max = RectTransformUtility.WorldToScreenPoint(cam, topRight);

            // AccessKit and UIA use a top-left origin; Unity screen space is
            // bottom-left, so the Y axis has to be flipped.
            node.SetBounds(
                Mathf.Min(min.x, max.x),
                Screen.height - Mathf.Max(min.y, max.y),
                Mathf.Abs(max.x - min.x),
                Mathf.Abs(max.y - min.y));
        }

        public virtual bool TryRefreshNode(ulong id, AccessNode into)
        {
            Selectable sel;
            if (!_selectableById.TryGetValue(id, out sel) || sel == null) return false;

            int line = (int)(id >> LineShift) - 1;
            if (line < 0) _typing = _boxes.ContainsKey(id) ? id : 0;
            if (!RefreshAllowedThisFrame()) return false;

            if (line >= 0)
            {
                // The box itself came first, so its text is fresh.
                TextBoxState box;
                if (!_boxes.TryGetValue(id - ((ulong)(line + 1) << LineShift), out box)) return false;
                AccessText.Lines(box.Text, _lines);
                if (line >= _lines.Count) return false;
                AccessText.FillRun(into, id, _lines[line]);
                return true;
            }

            int index, size;
            _setIndexById.TryGetValue(id, out index);
            _setSizeById.TryGetValue(id, out size);

            into.Reset(id, RoleFor(sel));
            PopulateNode(sel, into, index, size);
            return true;
        }

        /// <summary>
        /// One decision per frame, so the focused control and its children are refreshed
        /// together or not at all. A caret that moved does not wait: the screen reader reads the
        /// letter it lands on right after the key.
        /// </summary>
        private bool RefreshAllowedThisFrame()
        {
            if (RefreshInterval <= 0f) return true;
            int frame = Time.frameCount;
            if (frame != _refreshFrame)
            {
                _refreshFrame = frame;
                float now = Time.unscaledTime;
                _refreshAllowed = now >= _nextRefreshAt;
                if (_refreshAllowed) _nextRefreshAt = now + RefreshInterval;
            }
            if (!_refreshAllowed && _typing != 0)
            {
                Selectable sel;
                TextBoxState was, now;
                _refreshAllowed = _boxes.TryGetValue(_typing, out was) &&
                                  _selectableById.TryGetValue(_typing, out sel) && sel != null &&
                                  TextBoxes.TryRead(sel, out now) && !now.Same(was);
            }
            return _refreshAllowed;
        }

        protected virtual string FormatSliderValue(Slider s)
        {
            if (s.wholeNumbers) return Mathf.RoundToInt(s.value).ToString();
            float range = s.maxValue - s.minValue;
            if (range <= 0f) return s.value.ToString("0.##");
            // Percentages read far better than raw floats.
            int pct = Mathf.RoundToInt((s.value - s.minValue) / range * 100f);
            return pct + "%";
        }

        protected virtual AccessRole RoleFor(Selectable sel)
        {
            if (Compat.Is<Button>(sel)) return AccessRole.Button;
            if (Compat.Is<Scrollbar>(sel)) return AccessRole.ScrollBar;
            if (Compat.Is<Slider>(sel)) return AccessRole.Slider;
            if (Compat.Is<Dropdown>(sel)) return AccessRole.ComboBox;

            var toggle = Compat.As<Toggle>(sel);
            if (toggle != null)
            {
                if (DropLists.IsOption(sel)) return AccessRole.ListBoxOption;
                return toggle.group != null ? AccessRole.RadioButton : AccessRole.CheckBox;
            }

            TextBoxState box;
            if (TextBoxes.TryRead(sel, out box))
            {
                if (box.Password) return AccessRole.PasswordInput;
                return box.ManyLines ? AccessRole.MultilineTextInput : AccessRole.TextInput;
            }

            return TmpSupport.RoleFor(sel);
        }

        /// <summary>
        /// Label resolution, in priority order: an explicit override component,
        /// the control's own text children, a nearby non-interactive sibling, then
        /// the GameObject name as a last resort.
        /// </summary>
        protected virtual string ExtractLabel(Selectable sel)
        {
            string overLabel, overDescription;
            if (A11yLabels.TryGet(sel.gameObject, out overLabel, out overDescription) &&
                !string.IsNullOrEmpty(overLabel))
                return overLabel;

            string text = FindTextInChildren(sel.transform);
            if (!string.IsNullOrEmpty(text)) return text;

            // A scroll bar's siblings are the viewport it scrolls, so the sibling search named
            // it after the first row of the list, and its object name ("Scrollbar Vertical")
            // repeats the role the screen reader already says.
            var scrollbar = Compat.As<Scrollbar>(sel);
            if (scrollbar != null) return ScrollbarLabel(sel.gameObject.name, scrollbar);

            // Settings rows usually put the label beside the control rather than
            // inside it, so check siblings before giving up.
            var parent = sel.transform.parent;
            if (parent != null)
            {
                for (int i = 0; i < parent.childCount; i++)
                {
                    var child = parent.GetChild(i);
                    if (child == sel.transform) continue;
                    if (child.GetComponent<Selectable>() != null) continue;
                    text = FindTextInChildren(child);
                    if (!string.IsNullOrEmpty(text)) return text;
                }
            }

            return Humanize(sel.gameObject.name);
        }

        protected static string FindTextInChildren(Transform root)
        {
            var legacy = root.GetComponentsInChildren<Text>(false);
            for (int i = 0; i < legacy.Length; i++)
            {
                var t = Clean(legacy[i].text);
                if (!string.IsNullOrEmpty(t)) return t;
            }
            return TmpSupport.FindText(root);
        }

        private static string PlaceholderOf(Selectable sel)
        {
            var input = Compat.As<InputField>(sel);
            return ExtractText(input != null ? input.placeholder : TmpSupport.PlaceholderOf(sel));
        }

        protected static string ExtractText(Graphic g)
        {
            var t = Compat.As<Text>(g);
            if (t != null) return Clean(t.text);
            return g != null ? TmpSupport.GetText(g) : null;
        }

        /// <summary>
        /// Strips Unity rich-text markup, which a screen reader would spell out, and zero-width
        /// characters: TextMeshPro input fields append U+200B to their text, which some symbol
        /// levels read aloud.
        /// </summary>
        public static string Clean(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            if (s.IndexOf('<') < 0 && !HasZeroWidth(s)) return s.Trim();
            s = SpritesAsWords(s);
            var sb = new System.Text.StringBuilder(s.Length);
            bool inTag = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '<')
                {
                    inTag = true;
                    // A line break joined the words around it ("perk.<br>Before" read "perk.Before").
                    if (string.Compare(s, i, "<br", 0, 3, StringComparison.OrdinalIgnoreCase) == 0) sb.Append(' ');
                    continue;
                }
                if (c == '>') { inTag = false; continue; }
                if (!inTag && !IsZeroWidth(c)) sb.Append(c);
            }
            return CollapseSpaces(sb.ToString()).Trim();
        }

        private static readonly System.Text.RegularExpressions.Regex SpriteTag =
            new System.Text.RegularExpressions.Regex(@"<sprite[^>]*?name\s*=\s*[""']?([^""'>\s]+)[""']?[^>]*>",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// What a sprite reads as, by sprite name (any case), for names that are not words. A
        /// game's "ArrowRight" between a trigger and its effect reads better as ":". An empty
        /// string drops the sprite. Text starting with punctuation attaches to the word before.
        /// Set by the host at startup.
        /// </summary>
        public static readonly Dictionary<string, string> SpriteText =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// TextMesh Pro sprites often stand for a word: "+2&lt;sprite name=Attack&gt;". Stripping
        /// the tag with the rest lost it ("+2"). A sprite reads as its name, split at capitals,
        /// unless the text right after it already says that word ("[mana icon] mana"), or as
        /// its <see cref="SpriteText"/> entry.
        /// </summary>
        public static string SpritesAsWords(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf("<sprite", StringComparison.OrdinalIgnoreCase) < 0) return s;
            // A loop rather than a MatchEvaluator lambda: the IL2CPP build's references lack the
            // NullableAttribute such a lambda needs.
            var sb = new System.Text.StringBuilder(s.Length);
            int last = 0;
            foreach (System.Text.RegularExpressions.Match m in SpriteTag.Matches(s))
            {
                sb.Append(s, last, m.Index - last);
                last = m.Index + m.Length;
                if (SpriteText.TryGetValue(m.Groups[1].Value, out string mapped))
                {
                    if (mapped.Length > 0 && !char.IsLetterOrDigit(mapped[0]))
                        while (sb.Length > 0 && sb[sb.Length - 1] == ' ') sb.Length--;
                    sb.Append(mapped).Append(' ');
                    continue;
                }
                string word = System.Text.RegularExpressions.Regex.Replace(m.Groups[1].Value, "(?<=[a-z])(?=[A-Z0-9])", " ");
                string rest = s.Substring(last).TrimStart();
                sb.Append(rest.StartsWith(word, StringComparison.OrdinalIgnoreCase) ? " " : " " + word + " ");
            }
            sb.Append(s, last, s.Length - last);
            return sb.ToString();
        }

        private static string CollapseSpaces(string s)
        {
            if (s.IndexOf("  ", StringComparison.Ordinal) < 0) return s;
            var sb = new System.Text.StringBuilder(s.Length);
            bool space = false;
            foreach (char c in s)
            {
                if (c == ' ')
                {
                    if (space) continue;
                    space = true;
                }
                else
                {
                    space = false;
                }
                sb.Append(c);
            }
            return sb.ToString();
        }

        private static bool IsZeroWidth(char c) =>
            c == '​' || c == '‌' || c == '‍' || c == '⁠' || c == '﻿';

        private static bool HasZeroWidth(string s)
        {
            for (int i = 0; i < s.Length; i++)
                if (IsZeroWidth(s[i])) return true;
            return false;
        }

        /// <summary>
        /// A scroll bar's object name without the words for its role ("Scrollbar Vertical" ->
        /// "Vertical"), or its orientation when nothing else is left.
        /// </summary>
        protected static string ScrollbarLabel(string objectName, Scrollbar scrollbar)
        {
            string name = " " + Humanize(objectName) + " ";
            foreach (var word in new[] { " Scrollbar ", " Scroll Bar ", " Scroll ", " Bar " })
            {
                int at;
                while ((at = name.IndexOf(word, StringComparison.OrdinalIgnoreCase)) >= 0)
                    name = name.Remove(at, word.Length - 1);
            }
            name = name.Trim();
            if (name.Length > 0) return name;
            return scrollbar.direction == Scrollbar.Direction.BottomToTop ||
                   scrollbar.direction == Scrollbar.Direction.TopToBottom
                ? "Vertical" : "Horizontal";
        }

        /// <summary>"MasterVolumeSlider" -> "Master Volume Slider". Last-resort labelling.</summary>
        protected static string Humanize(string name)
        {
            if (string.IsNullOrEmpty(name)) return name;
            var sb = new System.Text.StringBuilder(name.Length + 8);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c == '_' || c == '-') { sb.Append(' '); continue; }
                if (i > 0 && char.IsUpper(c) && !char.IsUpper(name[i - 1])) sb.Append(' ');
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        /// <summary>
        /// Instance ids are stable for a GameObject's lifetime, which is what the
        /// tree diff needs. Low ids are reserved for "none", the root and the announcer.
        /// </summary>
        public static ulong StableId(GameObject go)
        {
            unchecked
            {
                ulong id = (ulong)(uint)go.GetInstanceID();
                return id < 1024 ? id + 1024 : id;
            }
        }

        // ---- Interaction --------------------------------------------------------

        public virtual void OnFocusChanged(ulong nodeId)
        {
            Selectable sel;
            if (!_selectableById.TryGetValue(nodeId, out sel) || sel == null) return;
            var es = EventSystem.current;
            if (es != null && es.currentSelectedGameObject != sel.gameObject)
                es.SetSelectedGameObject(sel.gameObject);
        }

        public virtual bool PerformAction(PendingAction action)
        {
            Selectable sel;
            if (!_selectableById.TryGetValue(action.TargetNode, out sel) || sel == null) return false;

            switch (action.Action)
            {
                case AccessAction.Focus:
                    OnFocusChanged(action.TargetNode);
                    return true;

                case AccessAction.Click:
                    return Activate(sel);

                case AccessAction.Expand:
                    return DropLists.Show(sel, true) || Activate(sel);

                case AccessAction.Collapse:
                    return DropLists.Show(sel, false);

                case AccessAction.Increment:
                    return Nudge(sel, +1);

                case AccessAction.Decrement:
                    return Nudge(sel, -1);

                case AccessAction.SetValue:
                    return SetValue(sel, action);
            }
            return false;
        }

        protected virtual bool SetValue(Selectable sel, PendingAction action)
        {
            if (action.HasNumericValue)
            {
                var slider = Compat.As<Slider>(sel);
                if (slider != null)
                {
                    slider.value = Mathf.Clamp((float)action.NumericValue, slider.minValue, slider.maxValue);
                    return true;
                }
                var scrollbar = Compat.As<Scrollbar>(sel);
                if (scrollbar != null)
                {
                    scrollbar.value = Mathf.Clamp01((float)action.NumericValue);
                    return true;
                }
            }

            return action.StringValue != null && IsEffectivelyInteractable(sel) &&
                   TextBoxes.TryWrite(sel, action.StringValue);
        }

        public virtual bool Activate(Selectable sel)
        {
            if (sel == null || !IsEffectivelyInteractable(sel)) return false;

            var toggle = Compat.As<Toggle>(sel);
            if (toggle != null) { toggle.isOn = !toggle.isOn; return true; }

            if (DropLists.Show(sel, !DropLists.IsOpen(sel))) return true;

            // Route through the EventSystem rather than calling onClick directly:
            // games commonly attach their own ISubmitHandler for sounds and state.
            var es = EventSystem.current;
            if (es == null) return false;
            var data = new BaseEventData(es);
            if (ExecuteEvents.Execute(sel.gameObject, data, ExecuteEvents.submitHandler)) return true;

            // Some games only wire up pointer clicks, so fall back to those.
            var pointer = new PointerEventData(es) { button = PointerEventData.InputButton.Left };
            return ExecuteEvents.Execute(sel.gameObject, pointer, ExecuteEvents.pointerClickHandler);
        }

        public virtual bool Nudge(Selectable sel, int direction)
        {
            var slider = Compat.As<Slider>(sel);
            if (slider != null)
            {
                float step = slider.wholeNumbers ? 1f : (slider.maxValue - slider.minValue) / 20f;
                slider.value = Mathf.Clamp(slider.value + step * direction, slider.minValue, slider.maxValue);
                return true;
            }

            var scrollbar = Compat.As<Scrollbar>(sel);
            if (scrollbar != null)
            {
                scrollbar.value = Mathf.Clamp01(scrollbar.value + 0.1f * direction);
                return true;
            }

            var dropdown = Compat.As<Dropdown>(sel);
            if (dropdown != null && dropdown.options.Count > 0)
            {
                int next = dropdown.value + direction;
                if (next < 0) next = dropdown.options.Count - 1;
                if (next >= dropdown.options.Count) next = 0;
                dropdown.value = next;
                return true;
            }

            return TmpSupport.TryNudge(sel, direction);
        }

        public Selectable Resolve(ulong nodeId)
        {
            Selectable sel;
            return _selectableById.TryGetValue(nodeId, out sel) ? sel : null;
        }
    }

#if !IL2CPP
    /// <summary>
    /// Drop this on a GameObject to override what the scanner would guess. Mono only: IL2CPP
    /// cannot add an unregistered MonoBehaviour, so use <see cref="A11yLabels"/> there.
    /// </summary>
    public class A11yLabel : MonoBehaviour
    {
        public string Label;
        public string Description;
    }
#endif

#if IL2CPP
    /// <summary>
    /// TextMeshPro under IL2CPP. The reflection shim the Mono build uses cannot work here: the
    /// interop types only answer TryCast, and the overloads take Il2CppSystem.Type, so this build
    /// references Unity.TextMeshPro directly.
    /// </summary>
    internal static class TmpSupport
    {
        internal static string FindText(Transform root)
        {
            var comps = root.GetComponentsInChildren<TMPro.TMP_Text>(false);
            for (int i = 0; i < comps.Length; i++)
            {
                var s = UGuiSource.Clean(comps[i].text);
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return null;
        }

        internal static string GetText(Component c)
        {
            var t = Compat.As<TMPro.TMP_Text>(c);
            return t != null ? UGuiSource.Clean(t.text) : null;
        }

        internal static AccessRole RoleFor(Selectable sel)
        {
            if (Compat.Is<TMPro.TMP_Dropdown>(sel)) return AccessRole.ComboBox;
            return AccessRole.Button;
        }

        internal static bool TryDescribe(Selectable sel, AccessNode node)
        {
            var dropdown = Compat.As<TMPro.TMP_Dropdown>(sel);
            if (dropdown != null)
            {
                var caption = dropdown.captionText;
                node.Value = caption != null ? UGuiSource.Clean(caption.text) : null;
                node.Expanded = DropLists.IsOpen(sel);
                node.AddAction(AccessAction.Click)
                    .AddAction(AccessAction.Expand)
                    .AddAction(AccessAction.Collapse)
                    .AddAction(AccessAction.Increment)
                    .AddAction(AccessAction.Decrement);
                return true;
            }

            return false;
        }

        internal static Graphic PlaceholderOf(Selectable sel)
        {
            var input = Compat.As<TMPro.TMP_InputField>(sel);
            return input != null ? input.placeholder : null;
        }

        internal static bool TryReadBox(Selectable sel, out TextBoxState box)
        {
            box = default(TextBoxState);
            var input = Compat.As<TMPro.TMP_InputField>(sel);
            if (input == null) return false;
            box.Text = input.text;
            box.Anchor = input.selectionStringAnchorPosition;
            box.Caret = input.selectionStringFocusPosition;
            box.Password = input.contentType == TMPro.TMP_InputField.ContentType.Password ||
                           input.inputType == TMPro.TMP_InputField.InputType.Password;
            box.ManyLines = input.multiLine;
            box.ReadOnly = input.readOnly;
            box.Finish(input.asteriskChar);
            return true;
        }

        internal static bool TryWriteBox(Selectable sel, string text)
        {
            var input = Compat.As<TMPro.TMP_InputField>(sel);
            if (input == null) return false;
            input.text = text;
            return true;
        }

        internal static bool TryGetList(Selectable sel, out DropListState state)
        {
            state = default(DropListState);
            var dropdown = Compat.As<TMPro.TMP_Dropdown>(sel);
            if (dropdown == null) return false;
            state.List = dropdown.m_Dropdown;
            state.Blocker = dropdown.m_Blocker;
            state.Finish(sel);
            return true;
        }

        internal static bool IsOption(Selectable sel) =>
            sel.GetComponent<TMPro.TMP_Dropdown.DropdownItem>() != null;

        internal static bool ShowList(Selectable sel, bool show)
        {
            var dropdown = Compat.As<TMPro.TMP_Dropdown>(sel);
            if (dropdown == null) return false;
            if (show) dropdown.Show(); else dropdown.Hide();
            return true;
        }

        internal static bool TryNudge(Selectable sel, int direction)
        {
            var dropdown = Compat.As<TMPro.TMP_Dropdown>(sel);
            if (dropdown == null || dropdown.options == null || dropdown.options.Count == 0) return false;

            int count = dropdown.options.Count;
            int next = dropdown.value + direction;
            if (next < 0) next = count - 1;
            if (next >= count) next = 0;
            dropdown.value = next;
            return true;
        }
    }
#else
    /// <summary>
    /// Reflection shim for TextMeshPro. TMP ships in most but not all games, and
    /// hard-referencing it would make this assembly fail to load where it is absent.
    /// </summary>
    internal static class TmpSupport
    {
        private static bool _probed;
        private static Type _tmpText, _tmpInputField, _tmpDropdown, _optionType;
        private static System.Reflection.PropertyInfo _textProp;
        private static System.Reflection.PropertyInfo _boxText, _boxAnchor, _boxCaret, _boxContent, _boxInput,
            _boxManyLines, _boxReadOnly, _boxMask, _boxPlaceholder;
        private static System.Reflection.FieldInfo _listField, _blockerField;
        private static System.Reflection.MethodInfo _showList, _hideList;

        private static void Probe()
        {
            if (_probed) return;
            _probed = true;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                try
                {
                    if (_tmpText == null) _tmpText = asm.GetType("TMPro.TMP_Text");
                    if (_tmpInputField == null) _tmpInputField = asm.GetType("TMPro.TMP_InputField");
                    if (_tmpDropdown == null) _tmpDropdown = asm.GetType("TMPro.TMP_Dropdown");
                }
                catch (System.Reflection.ReflectionTypeLoadException) { }
            }
            if (_tmpText != null) _textProp = _tmpText.GetProperty("text");
            // Looked up once: an edit box is read every frame while the player types in it.
            if (_tmpInputField != null)
            {
                _boxText = _tmpInputField.GetProperty("text");
                _boxAnchor = _tmpInputField.GetProperty("selectionStringAnchorPosition") ??
                             _tmpInputField.GetProperty("selectionAnchorPosition");
                _boxCaret = _tmpInputField.GetProperty("selectionStringFocusPosition") ??
                            _tmpInputField.GetProperty("selectionFocusPosition");
                _boxContent = _tmpInputField.GetProperty("contentType");
                _boxInput = _tmpInputField.GetProperty("inputType");
                _boxManyLines = _tmpInputField.GetProperty("multiLine");
                _boxReadOnly = _tmpInputField.GetProperty("readOnly");
                _boxMask = _tmpInputField.GetProperty("asteriskChar");
                _boxPlaceholder = _tmpInputField.GetProperty("placeholder");
            }
            if (_tmpDropdown != null)
            {
                var hidden = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                             System.Reflection.BindingFlags.NonPublic;
                _optionType = _tmpDropdown.GetNestedType("DropdownItem", hidden);
                _listField = _tmpDropdown.GetField("m_Dropdown", hidden);
                _blockerField = _tmpDropdown.GetField("m_Blocker", hidden);
                _showList = _tmpDropdown.GetMethod("Show", Type.EmptyTypes);
                _hideList = _tmpDropdown.GetMethod("Hide", Type.EmptyTypes);
            }
        }

        internal static string FindText(Transform root)
        {
            Probe();
            if (_tmpText == null || _textProp == null) return null;
            var comps = root.GetComponentsInChildren(_tmpText, false);
            for (int i = 0; i < comps.Length; i++)
            {
                var s = UGuiSource.Clean((string)_textProp.GetValue(comps[i], null));
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return null;
        }

        internal static string GetText(Component c)
        {
            Probe();
            if (_tmpText == null || _textProp == null || !_tmpText.IsInstanceOfType(c)) return null;
            return UGuiSource.Clean((string)_textProp.GetValue(c, null));
        }

        internal static AccessRole RoleFor(Selectable sel)
        {
            Probe();
            if (_tmpDropdown != null && _tmpDropdown.IsInstanceOfType(sel)) return AccessRole.ComboBox;
            return AccessRole.Button;
        }

        internal static bool TryDescribe(Selectable sel, AccessNode node)
        {
            Probe();
            if (_tmpDropdown != null && _tmpDropdown.IsInstanceOfType(sel))
            {
                var caption = _tmpDropdown.GetProperty("captionText")?.GetValue(sel, null) as Component;
                node.Value = caption != null ? GetText(caption) : null;
                node.Expanded = DropLists.IsOpen(sel);
                node.AddAction(AccessAction.Click)
                    .AddAction(AccessAction.Expand)
                    .AddAction(AccessAction.Collapse)
                    .AddAction(AccessAction.Increment)
                    .AddAction(AccessAction.Decrement);
                return true;
            }

            return false;
        }

        private static bool IsBox(Selectable sel)
        {
            Probe();
            return _tmpInputField != null && _tmpInputField.IsInstanceOfType(sel);
        }

        private static object Read(System.Reflection.PropertyInfo property, Selectable sel) =>
            property != null ? property.GetValue(sel, null) : null;

        internal static Graphic PlaceholderOf(Selectable sel) =>
            IsBox(sel) ? Read(_boxPlaceholder, sel) as Graphic : null;

        internal static bool TryReadBox(Selectable sel, out TextBoxState box)
        {
            box = default(TextBoxState);
            if (!IsBox(sel)) return false;
            box.Text = Read(_boxText, sel) as string;
            box.Anchor = (Read(_boxAnchor, sel) as int?) ?? 0;
            box.Caret = (Read(_boxCaret, sel) as int?) ?? 0;
            box.Password = IsPassword(_boxContent, sel) || IsPassword(_boxInput, sel);
            box.ManyLines = (Read(_boxManyLines, sel) as bool?) ?? false;
            box.ReadOnly = (Read(_boxReadOnly, sel) as bool?) ?? false;
            box.Finish((Read(_boxMask, sel) as char?) ?? '*');
            return true;
        }

        private static bool IsPassword(System.Reflection.PropertyInfo kind, Selectable sel)
        {
            var value = Read(kind, sel);
            return value != null && value.ToString() == "Password";
        }

        internal static bool TryWriteBox(Selectable sel, string text)
        {
            if (!IsBox(sel) || _boxText == null) return false;
            _boxText.SetValue(sel, text, null);
            return true;
        }

        internal static bool TryGetList(Selectable sel, out DropListState state)
        {
            Probe();
            state = default(DropListState);
            if (_tmpDropdown == null || !_tmpDropdown.IsInstanceOfType(sel)) return false;
            state.List = _listField != null ? _listField.GetValue(sel) as GameObject : null;
            state.Blocker = _blockerField != null ? _blockerField.GetValue(sel) as GameObject : null;
            state.Finish(sel);
            return true;
        }

        internal static bool IsOption(Selectable sel)
        {
            Probe();
            return _optionType != null && sel.GetComponent(_optionType) != null;
        }

        internal static bool ShowList(Selectable sel, bool show)
        {
            Probe();
            var method = show ? _showList : _hideList;
            if (_tmpDropdown == null || !_tmpDropdown.IsInstanceOfType(sel) || method == null) return false;
            method.Invoke(sel, null);
            return true;
        }

        internal static bool TryNudge(Selectable sel, int direction)
        {
            Probe();
            if (_tmpDropdown == null || !_tmpDropdown.IsInstanceOfType(sel)) return false;

            var valueProp = _tmpDropdown.GetProperty("value");
            var optionsProp = _tmpDropdown.GetProperty("options");
            if (valueProp == null || optionsProp == null) return false;

            var options = optionsProp.GetValue(sel, null) as System.Collections.IList;
            if (options == null || options.Count == 0) return false;

            int current = (int)valueProp.GetValue(sel, null);
            int next = current + direction;
            if (next < 0) next = options.Count - 1;
            if (next >= options.Count) next = 0;
            valueProp.SetValue(sel, next, null);
            return true;
        }
    }
#endif
}
