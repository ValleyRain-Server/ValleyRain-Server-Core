using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace ValleyRain.Cli.Tui
{
    /// <summary>
    /// Alternate-screen frame buffer. Rows are compared with the previous frame and only
    /// changed ones are rewritten, so a 12.5 Hz refresh does not flicker or scroll.
    /// </summary>
    internal sealed class TuiScreen
    {
        private const string EnterAlternateScreen = "\u001b[?1049h";
        private const string LeaveAlternateScreen = "\u001b[?1049l";
        private const string HideCursor = "\u001b[?25l";
        private const string ShowCursor = "\u001b[?25h";
        private const string DisableWrap = "\u001b[?7l";
        private const string EnableWrap = "\u001b[?7h";
        // Button-event tracking (1002) reports drag motions while a button is held, which lets
        // the TUI implement CLI-style text selection; 1006 switches reports to SGR coordinates.
        private const string EnableMouse = "\u001b[?1002h\u001b[?1006h";
        private const string DisableMouse = "\u001b[?1002l\u001b[?1006l";
        private const string ReverseOn = "\u001b[7m";
        private const string ReverseOff = "\u001b[27m";

        private readonly List<string> previous = new();
        private readonly List<string> plainRows = new();
        private bool entered;

        private bool selecting;
        private int selectionAnchorRow;
        private int selectionAnchorColumn;
        private int selectionFocusRow;
        private int selectionFocusColumn;

        public int Width { get; private set; } = 120;
        public int Height { get; private set; } = 30;

        /// <summary>True when a drag actually spans more than the cell where it started.</summary>
        public bool HasSelection =>
            selecting &&
            (selectionAnchorRow != selectionFocusRow || selectionAnchorColumn != selectionFocusColumn);

        public void BeginSelection(int row, int column)
        {
            selecting = true;
            selectionAnchorRow = selectionFocusRow = Math.Clamp(row, 0, Height - 1);
            selectionAnchorColumn = selectionFocusColumn = Math.Clamp(column, 0, Width - 1);
        }

        public void DragSelection(int row, int column)
        {
            if (!selecting)
                return;
            selectionFocusRow = Math.Clamp(row, 0, Height - 1);
            selectionFocusColumn = Math.Clamp(column, 0, Width - 1);
        }

        public void ClearSelection()
        {
            selecting = false;
            selectionAnchorRow = selectionFocusRow = 0;
            selectionAnchorColumn = selectionFocusColumn = 0;
        }

        public string GetRowText(int row)
        {
            row = Math.Clamp(row, 0, Height - 1);
            return row < plainRows.Count ? plainRows[row] : "";
        }

        public string GetSelectedText()
        {
            if (!HasSelection)
                return "";

            GetSelectionBounds(out int startRow, out int startColumn, out int endRow, out int endColumn);
            var sb = new StringBuilder();
            for (int row = startRow; row <= endRow; row++)
            {
                string plain = row < plainRows.Count ? plainRows[row] : "";
                int from = row == startRow ? startColumn : 0;
                int toExclusive = row == endRow ? endColumn + 1 : Width;
                if (row > startRow)
                    sb.Append('\n');
                sb.Append(ExtractColumns(plain, from, toExclusive).TrimEnd());
            }
            return sb.ToString();
        }

        public void Enter()
        {
            if (entered)
                return;

            entered = true;
            ClearSelection();
            var sb = new StringBuilder();
            sb.Append(EnterAlternateScreen);
            sb.Append(HideCursor);
            sb.Append(DisableWrap);
            sb.Append("\u001b[2J\u001b[H");
            if (!Console.IsInputRedirected)
                sb.Append(EnableMouse);
            Write(sb.ToString());

            Measure();
            previous.Clear();
        }

        public void Exit()
        {
            if (!entered)
                return;

            entered = false;
            ClearSelection();
            var sb = new StringBuilder();
            sb.Append(Style.Reset);
            sb.Append(DisableMouse);
            sb.Append(EnableWrap);
            sb.Append(ShowCursor);
            sb.Append(LeaveAlternateScreen);
            Write(sb.ToString());
        }

        /// <summary>Re-reads the terminal size. Returns true when it changed.</summary>
        public bool Measure()
        {
            int width;
            int height;
            try
            {
                width = Console.WindowWidth;
                height = Console.WindowHeight;
            }
            catch
            {
                width = 120;
                height = 30;
            }

            if (width <= 0)
                width = 120;
            if (height <= 0)
                height = 30;

            // The dashboard needs room for its three zones; clamp instead of drawing nonsense.
            width = Math.Max(width, 50);
            height = Math.Max(height, 14);

            bool changed = width != Width || height != Height;
            Width = width;
            Height = height;
            if (changed)
                Clear();
            return changed;
        }

        public void Clear()
        {
            previous.Clear();
            ClearSelection();
            Write("\u001b[2J\u001b[H");
        }

        public void Invalidate() => previous.Clear();

        /// <summary>
        /// Writes one frame. <paramref name="rows"/> shorter than the screen is padded with
        /// blank rows; every row is trimmed/padded to exactly <see cref="Width"/> columns.
        /// </summary>
        public void Render(IReadOnlyList<string> rows, int cursorRow, int cursorColumn, bool showCursor)
        {
            while (previous.Count < Height)
                previous.Add("");
            while (plainRows.Count < Height)
                plainRows.Add("");
            if (plainRows.Count > Height)
                plainRows.RemoveRange(Height, plainRows.Count - Height);

            var sb = new StringBuilder(rows.Count * (Width + 16));
            for (int y = 0; y < Height; y++)
            {
                string row = y < rows.Count ? rows[y] ?? "" : "";
                string fitted = TuiText.Fit(row, Width);
                plainRows[y] = Style.Strip(fitted);
                string display = HasSelection ? HighlightSelection(fitted, y) : fitted;
                if (previous[y] == display)
                    continue;

                sb.Append("\u001b[").Append(y + 1).Append(";1H");
                sb.Append(Style.Reset).Append(display);
                previous[y] = display;
            }

            if (showCursor)
            {
                int row = Math.Clamp(cursorRow, 0, Height - 1);
                int column = Math.Clamp(cursorColumn, 0, Width - 1);
                sb.Append("\u001b[").Append(row + 1).Append(';').Append(column + 1).Append('H').Append(ShowCursor);
            }
            else
            {
                sb.Append(HideCursor);
            }

            if (sb.Length > 0)
                Write(sb.ToString());
        }

        private void GetSelectionBounds(out int startRow, out int startColumn, out int endRow, out int endColumn)
        {
            if (selectionAnchorRow < selectionFocusRow ||
                (selectionAnchorRow == selectionFocusRow && selectionAnchorColumn <= selectionFocusColumn))
            {
                startRow = selectionAnchorRow;
                startColumn = selectionAnchorColumn;
                endRow = selectionFocusRow;
                endColumn = selectionFocusColumn;
            }
            else
            {
                startRow = selectionFocusRow;
                startColumn = selectionFocusColumn;
                endRow = selectionAnchorRow;
                endColumn = selectionAnchorColumn;
            }
        }

        private string HighlightSelection(string fitted, int row)
        {
            GetSelectionBounds(out int startRow, out int startColumn, out int endRow, out int endColumn);
            if (row < startRow || row > endRow)
                return fitted;

            int from = row == startRow ? startColumn : 0;
            int toExclusive = row == endRow ? endColumn + 1 : Width;
            if (toExclusive <= from)
                return fitted;

            var sb = new StringBuilder(fitted.Length + 32);
            int column = 0;
            bool reverse = false;
            for (int i = 0; i < fitted.Length;)
            {
                char c = fitted[i];
                if (c == '\u001b' && i + 1 < fitted.Length && fitted[i + 1] == '[')
                {
                    int j = i + 2;
                    while (j < fitted.Length && (char.IsDigit(fitted[j]) || fitted[j] == ';'))
                        j++;
                    if (j < fitted.Length && fitted[j] == 'm')
                    {
                        sb.Append(fitted, i, j - i + 1);
                        if (reverse)
                            sb.Append(ReverseOn);
                        i = j + 1;
                        continue;
                    }
                }

                int width = Style.CharWidth(c);
                bool selected = column >= from && column < toExclusive;
                if (selected && !reverse)
                {
                    sb.Append(ReverseOn);
                    reverse = true;
                }
                else if (!selected && reverse)
                {
                    sb.Append(ReverseOff);
                    reverse = false;
                }

                sb.Append(c);
                column += width;
                i++;
            }

            if (reverse)
                sb.Append(ReverseOff);
            return sb.ToString();
        }

        private static string ExtractColumns(string text, int from, int toExclusive)
        {
            if (string.IsNullOrEmpty(text) || toExclusive <= from)
                return "";

            var sb = new StringBuilder();
            int column = 0;
            foreach (char c in text)
            {
                int width = Style.CharWidth(c);
                if (width <= 0)
                {
                    sb.Append(c);
                    continue;
                }
                if (column >= from && column < toExclusive)
                    sb.Append(c);
                column += width;
                if (column >= toExclusive)
                    break;
            }
            return sb.ToString();
        }

        private static void Write(string text)
        {
            try
            {
                Console.Out.Write(text);
                Console.Out.Flush();
            }
            catch
            {
                // The console disappeared (window closed, service stop). The input loop will
                // notice EOF and the shutdown path restores what it can.
            }
        }
    }

    /// <summary>Minimal Windows clipboard writer used by the TUI right-click copy feature.</summary>
    internal static class TuiClipboard
    {
        private const uint CfUnicodeText = 13;
        private const uint GmemMoveable = 0x0002;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool OpenClipboard(IntPtr hWndNewOwner);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool CloseClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool EmptyClipboard();

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalLock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalUnlock(IntPtr hMem);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr GlobalFree(IntPtr hMem);

        public static bool TrySetText(string text)
        {
            if (string.IsNullOrEmpty(text) || !OperatingSystem.IsWindows())
                return false;

            IntPtr memory = IntPtr.Zero;
            try
            {
                byte[] bytes = Encoding.Unicode.GetBytes(text + "\0");
                memory = GlobalAlloc(GmemMoveable, (UIntPtr)(uint)bytes.Length);
                if (memory == IntPtr.Zero)
                    return false;

                IntPtr pointer = GlobalLock(memory);
                if (pointer == IntPtr.Zero)
                    return false;

                try
                {
                    Marshal.Copy(bytes, 0, pointer, bytes.Length);
                }
                finally
                {
                    GlobalUnlock(memory);
                }

                bool opened = false;
                for (int attempt = 0; attempt < 10 && !opened; attempt++)
                {
                    opened = OpenClipboard(IntPtr.Zero);
                    if (!opened)
                        Thread.Sleep(15);
                }
                if (!opened)
                    return false;

                try
                {
                    if (!EmptyClipboard())
                        return false;
                    if (SetClipboardData(CfUnicodeText, memory) == IntPtr.Zero)
                        return false;
                    memory = IntPtr.Zero; // ownership transferred to the clipboard
                    return true;
                }
                finally
                {
                    CloseClipboard();
                }
            }
            catch
            {
                return false;
            }
            finally
            {
                if (memory != IntPtr.Zero)
                    GlobalFree(memory);
            }
        }
    }
}
