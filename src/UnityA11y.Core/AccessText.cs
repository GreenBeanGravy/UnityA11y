using System.Collections.Generic;
using System.Text;

namespace UnityA11y.Core
{
    /// <summary>
    /// Cuts the text of an edit box into one TextRun per line, and finds the caret's line and
    /// character. The screen reader then reads letters, words and lines by itself.
    /// </summary>
    public static class AccessText
    {
        /// <summary>
        /// Lines of a text, each with its line break. At least one, maybe empty: AccessKit needs
        /// a run to put the caret in.
        /// </summary>
        public static void Lines(string text, List<string> into)
        {
            into.Clear();
            if (text == null) text = "";
            int from = 0;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] != '\n') continue;
                into.Add(text.Substring(from, i + 1 - from));
                from = i + 1;
            }
            into.Add(text.Substring(from));
        }

        /// <summary>Counts the lines <see cref="Lines"/> would give.</summary>
        public static int CountLines(string text)
        {
            int count = 1;
            for (int i = 0; text != null && i < text.Length; i++)
                if (text[i] == '\n') count++;
            return count;
        }

        /// <summary>Turns the node into a TextRun with this line.</summary>
        public static void FillRun(AccessNode node, ulong id, string line)
        {
            node.Reset(id, AccessRole.TextRun);
            node.Focusable = false;
            node.Value = line;
            node.Direction = TextDirection.LeftToRight;

            var lengths = new List<byte>(line.Length);
            var words = new List<byte>();
            for (int i = 0; i < line.Length; i++)
            {
                // AccessKit keeps a word start in one byte. Words past character 255 are left out.
                bool starts = !char.IsWhiteSpace(line[i]) && (i == 0 || char.IsWhiteSpace(line[i - 1]));
                if (starts && lengths.Count <= byte.MaxValue) words.Add((byte)lengths.Count);
                int size = IsPair(line, i) ? 2 : 1;
                lengths.Add((byte)Encoding.UTF8.GetByteCount(line.Substring(i, size)));
                i += size - 1;
            }
            node.CharacterLengths = lengths.ToArray();
            node.WordStarts = words.ToArray();
        }

        /// <summary>Finds the line and character for a place in the whole text.</summary>
        public static void Locate(List<string> lines, int at, out int line, out int character)
        {
            line = 0;
            while (line < lines.Count - 1 && at >= lines[line].Length) at -= lines[line++].Length;
            character = 0;
            string text = lines[line];
            for (int i = 0; i < at && i < text.Length; i += IsPair(text, i) ? 2 : 1) character++;
        }

        /// <summary>An emoji is two chars in the string, one to a reader.</summary>
        private static bool IsPair(string text, int at) =>
            char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]);
    }
}
