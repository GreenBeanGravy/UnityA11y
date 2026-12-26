using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace UnityA11y.Unity
{
    /// <summary>What an edit box shows, whichever of Unity's two kinds it is.</summary>
    internal struct TextBoxState
    {
        /// <summary>What is on screen. A password is its mask characters, never the real text.</summary>
        public string Text;
        /// <summary>Where a selection started. The same as Caret when nothing is selected.</summary>
        public int Anchor;
        public int Caret;
        public bool Password;
        public bool ManyLines;
        public bool ReadOnly;

        public bool Same(TextBoxState other) =>
            Text == other.Text && Anchor == other.Anchor && Caret == other.Caret;

        /// <summary>Hides a password, and keeps the caret inside the text.</summary>
        internal void Finish(char mask)
        {
            if (Text == null) Text = "";
            if (Password) Text = new string(mask == '\0' ? '*' : mask, Text.Length);
            Anchor = Mathf.Clamp(Anchor, 0, Text.Length);
            Caret = Mathf.Clamp(Caret, 0, Text.Length);
        }
    }

    /// <summary>InputField and TMP_InputField, read and written the same way.</summary>
    internal static class TextBoxes
    {
        public static bool TryRead(Selectable sel, out TextBoxState box)
        {
            var input = Compat.As<InputField>(sel);
            if (input == null) return TmpSupport.TryReadBox(sel, out box);

            box = new TextBoxState
            {
                Text = input.text,
                Anchor = input.selectionAnchorPosition,
                Caret = input.selectionFocusPosition,
                Password = input.contentType == InputField.ContentType.Password ||
                           input.inputType == InputField.InputType.Password,
                ManyLines = input.multiLine,
                ReadOnly = input.readOnly,
            };
            box.Finish(input.asteriskChar);
            return true;
        }

        public static bool TryWrite(Selectable sel, string text)
        {
            TextBoxState box;
            if (!TryRead(sel, out box) || box.Password || box.ReadOnly) return false;
            var input = Compat.As<InputField>(sel);
            if (input == null) return TmpSupport.TryWriteBox(sel, text);
            input.text = text;
            return true;
        }

        /// <summary>The edit box the player is on, if it is one.</summary>
        public static bool TryReadSelected(out TextBoxState box)
        {
            box = default(TextBoxState);
            var es = EventSystem.current;
            var go = es != null ? es.currentSelectedGameObject : null;
            var sel = go != null ? go.GetComponent<Selectable>() : null;
            return sel != null && sel.IsInteractable() && TryRead(sel, out box);
        }
    }
}
