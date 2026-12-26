using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityA11y.Unity
{
    /// <summary>What a dropdown shows while its list is open.</summary>
    internal struct DropListState
    {
        /// <summary>Holds the options. Fades out for a moment after closing.</summary>
        public GameObject List;
        /// <summary>Invisible button behind the list. A click beside the list closes it.</summary>
        public GameObject Blocker;
        public bool Open;

        /// <summary>
        /// Closing removes the blocker at once and selects the dropdown again. A game can have
        /// lists with no blocker, so a missing one alone proves nothing.
        /// </summary>
        internal void Finish(Selectable dropdown)
        {
            var es = EventSystem.current;
            Open = List != null &&
                   (Blocker != null || es == null || es.currentSelectedGameObject != dropdown.gameObject);
        }
    }

    /// <summary>Dropdown and TMP_Dropdown, and the list each one opens.</summary>
    internal static class DropLists
    {
#if !IL2CPP
        private const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        private static readonly System.Reflection.FieldInfo ListField = typeof(Dropdown).GetField("m_Dropdown", Hidden);
        private static readonly System.Reflection.FieldInfo BlockerField = typeof(Dropdown).GetField("m_Blocker", Hidden);
        private static readonly System.Type OptionType = typeof(Dropdown).GetNestedType("DropdownItem", Hidden);
#endif

        /// <summary>False when it is no dropdown.</summary>
        public static bool TryGet(Selectable sel, out DropListState state)
        {
            var dropdown = Compat.As<Dropdown>(sel);
            if (dropdown == null) return TmpSupport.TryGetList(sel, out state);
            state = new DropListState
            {
#if IL2CPP
                List = dropdown.m_Dropdown,
                Blocker = dropdown.m_Blocker,
#else
                List = ListField != null ? ListField.GetValue(dropdown) as GameObject : null,
                Blocker = BlockerField != null ? BlockerField.GetValue(dropdown) as GameObject : null,
#endif
            };
            state.Finish(sel);
            return true;
        }

        public static bool IsOpen(Selectable sel)
        {
            DropListState state;
            return TryGet(sel, out state) && state.Open;
        }

        /// <summary>Opens or closes the list. False when it is no dropdown.</summary>
        public static bool Show(Selectable sel, bool show)
        {
            DropListState state;
            if (!TryGet(sel, out state)) return false;
            if (state.Open == show) return true;
            var dropdown = Compat.As<Dropdown>(sel);
            if (dropdown == null) return TmpSupport.ShowList(sel, show);
            if (show) dropdown.Show(); else dropdown.Hide();
            return true;
        }

        /// <summary>One option in an open list. Unity puts a component on each.</summary>
        public static bool IsOption(Selectable sel)
        {
#if IL2CPP
            if (sel.GetComponent<Dropdown.DropdownItem>() != null) return true;
#else
            if (OptionType != null && sel.GetComponent(OptionType) != null) return true;
#endif
            return TmpSupport.IsOption(sel);
        }
    }
}
