using System.Collections.Generic;
using System.Text;

namespace UnityA11y.Core
{
    /// <summary>
    /// Turns the text of an edit box into what a TextRun needs: one run per line, each with its
    /// line break, and the caret as a line and a character in it. A screen reader then reads by
    /// letter, word and line on its own.
    /// </summary>
    public static class AccessText
    {
        /// <summary>
        /// The lines of a text, each with its line break. There is always one, if only an empty
        /// one, because AccessKit needs a run to put the caret in.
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

        /// <summary>How many lines <see cref="Lines"/> gives, without making them.</summary>
        public static int CountLines(string text)
        {
            int count = 1;
            for (int i = 0; text != null && i < text.Length; i++)
                if (text[i] == '\n') count++;
            return count;
        }

        /// <summary>Makes the node a TextRun with this line in it.</summary>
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
                // A word start is a byte in AccessKit, so words past character 255 stay unlisted.
                bool starts = !char.IsWhiteSpace(line[i]) && (i == 0 || char.IsWhiteSpace(line[i - 1]));
                if (starts && lengths.Count <= byte.MaxValue) words.Add((byte)lengths.Count);
                int size = IsPair(line, i) ? 2 : 1;
                lengths.Add((byte)Encoding.UTF8.GetByteCount(line.Substring(i, size)));
                i += size - 1;
            }
            node.CharacterLengths = lengths.ToArray();
            node.WordStarts = words.ToArray();
        }

        /// <summary>Where a place in the whole text is: which line, and which character of it.</summary>
        public static void Locate(List<string> lines, int at, out int line, out int character)
        {
            line = 0;
            while (line < lines.Count - 1 && at >= lines[line].Length) at -= lines[line++].Length;
            character = 0;
            string text = lines[line];
            for (int i = 0; i < at && i < text.Length; i += IsPair(text, i) ? 2 : 1) character++;
        }

        /// <summary>An emoji is two places in the string but one character to a reader.</summary>
        private static bool IsPair(string text, int at) =>
            char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]);
    }
}
