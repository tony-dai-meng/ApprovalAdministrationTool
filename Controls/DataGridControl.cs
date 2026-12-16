using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Data;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;
using ApprovalAdministrationTool.Models;

namespace ApprovalAdministrationTool.Controls
{
    /// <summary>Shows the approvals grid. Display only: it never calls Dataverse.</summary>
    /// <remarks>
    /// Column headers are drawn here so text never gets cut off: it wraps (preferring breaks after underscores and spaces,
    /// so logical names wrap too) and the header row grows to fit. A column whose table also has a friendly-values column
    /// (logical name + <see cref="ApprovalColumnValues.FriendlySuffix"/>) shows friendly values by default, with a switch icon
    /// in its header that swaps it to the stored values; the column is bound to whichever is shown, so sorting follows it.
    /// Each grid column's Name is its logical name; its DataPropertyName can point at the friendly-values column.
    /// </remarks>
    public partial class DataGridControl : UserControl
    {
        private const TextFormatFlags HeaderTextFlags = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.Left | TextFormatFlags.VerticalCenter;
        private const int HeaderHorizontalPadding = 4, HeaderVerticalPadding = 5; // each side
        private const int SortGlyphSpace = 16;         // room kept on the right for the sort arrow
        private const string SpacerColumnName = "spacer"; // an empty last column, so the last real column can always be dragged wider
        private const int SpacerMinimumWidth = 80;
        private const int ToolTipLineLength = 80;      // header hover text wraps at this many characters
        private const int ValueToggleIconSize = 16, ValueToggleIconSpace = ValueToggleIconSize + 4;

        private readonly HashSet<string> columnsShowingStoredValues = new HashSet<string>();
        private bool useLogicalNames, headerFitPending, handCursorShown;
        private Image valueToggleIcon, valueToggleIconActive; // drawn while a column shows friendly / stored values

        public DataGridControl()
        {
            InitializeComponent();
            Disposed += (sender, e) =>
            {
                foreach (var image in new[] { valueToggleIcon, valueToggleIconActive, filterIcon, filterIconActive }) image?.Dispose();
            };

            // Tick-box column (DataGridControl.Selection.cs).
            ApprovalGridView.CellFormatting += ApprovalGridView_CellFormatting;
            ApprovalGridView.CellMouseClick += ApprovalGridView_CellMouseClick;
            ApprovalGridView.KeyDown += ApprovalGridView_KeyDown;
            ApprovalGridView.CurrentCellChanged += (sender, e) => RaisePreviewIfChanged();
            ApprovalGridView.Sorted += (sender, e) =>
            {
                ApprovalGridView.InvalidateCell(-1, -1);
                RaisePreviewIfChanged();
            };
        }

        /// <summary>
        /// Shows the approvals and hides the ID column and the friendly-values columns. Column widths are fitted to the data
        /// and the friendly names once, here, so they stay the same when headers or values are switched.
        /// </summary>
        public void ShowApprovals(DataTable approvals)
        {
            if (approvals == null) throw new ArgumentNullException(nameof(approvals));

            // Start from no columns: the switchable columns are re-pointed at their friendly-values columns, so the grid no
            // longer treats them as its own auto-generated columns and would otherwise keep them alongside new ones.
            ApprovalGridView.DataSource = null;
            ApprovalGridView.Columns.Clear();
            ApprovalGridView.DataSource = approvals;
            if (!ApprovalGridView.Columns.Contains(SpacerColumnName))
                ApprovalGridView.Columns.Add(new DataGridViewTextBoxColumn
                {
                    Name = SpacerColumnName, HeaderText = string.Empty, ReadOnly = true, SortMode = DataGridViewColumnSortMode.NotSortable,
                    Resizable = DataGridViewTriState.False, AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill, MinimumWidth = SpacerMinimumWidth,
                });
            ApprovalGridView.Columns[SpacerColumnName].DisplayIndex = ApprovalGridView.Columns.Count - 1;
            SetUpSelectColumn(approvals);

            foreach (DataGridViewColumn column in ApprovalGridView.Columns)
            {
                if (column.Name == ApprovalColumns.Id || ApprovalColumns.Hidden.Contains(column.Name) || IsFriendlyValuesColumn(column)) column.Visible = false;
                else if (IsDataColumn(column))
                {
                    column.SortMode = DataGridViewColumnSortMode.Programmatic; // header clicks are handled here, so the icons do not also sort
                    if (HasFriendlyValues(column)) column.DataPropertyName = ValuesPropertyName(column);
                }
            }

            // Fit each column to its data, widened if needed so its friendly name fits on one line.
            SetHeaderTexts(logicalNames: false);
            foreach (var column in DataColumns())
            {
                ApprovalGridView.AutoResizeColumn(column.Index, DataGridViewAutoSizeColumnMode.AllCellsExceptHeader);
                column.Width = Math.Max(column.Width, TextRenderer.MeasureText(column.HeaderText ?? string.Empty, column.HeaderCell.InheritedStyle.Font, Size.Empty, HeaderTextFlags).Width + HeaderNonTextWidth(column) + 1);
                column.ToolTipText = HeaderToolTip(column.HeaderText, column.Name, HasFriendlyValues(column));
            }

            SetHeaderTexts(useLogicalNames);
            FitHeaderHeight();
            ApplyFilters();
            lastPreviewId = null; // always tell the preview after a load: the same approval may have new content
            RaisePreviewIfChanged();
        }

        /// <summary>Empties the grid (keeping its columns), so nothing from the last load can be ticked or acted on.</summary>
        public void Clear()
        {
            if (ApprovalGridView.DataSource is DataTable table) ShowApprovals(table.Clone());
        }

        /// <summary>Switches the headers between friendly (display) names and logical names, keeping the column widths.</summary>
        public void UseLogicalNameHeaders(bool logicalNames)
        {
            SetHeaderTexts(useLogicalNames = logicalNames);
            FitHeaderHeight();
            ApprovalGridView.Invalidate();
        }

        private void SetHeaderTexts(bool logicalNames)
        {
            if (ApprovalGridView.DataSource is DataTable table) foreach (var column in DataColumns()) column.HeaderText = logicalNames ? column.Name : table.Columns[column.Name].Caption;
        }

        /// <summary>
        /// Hover text for a column header: its friendly and logical names, its definition (if any), how to use the value
        /// switch (if any) and the filter, wrapped to <see cref="ToolTipLineLength"/> characters.
        /// </summary>
        internal static string HeaderToolTip(string friendlyName, string logicalName, bool hasValueSwitch) =>
            (friendlyName == logicalName ? logicalName : friendlyName + " (" + logicalName + ")")
            + (ApprovalColumnDefinitions.ByLogicalName.TryGetValue(logicalName, out var definition) ? "\n\n" + WrapWords(definition) : string.Empty)
            + (hasValueSwitch ? "\n\n" + WrapWords("Click the ⇄ icon in this header to switch this column between friendly values and the values stored in Dataverse.") : string.Empty)
            + "\n\n" + WrapWords("Click the filter icon in this header to show only rows with the values you tick. Filters on different columns apply together: a row is shown only if it matches every one.");

        internal static string WrapWords(string text)
        {
            var lines = new List<string> { string.Empty };
            foreach (var word in text.Split(' '))
            {
                var line = lines[lines.Count - 1];
                if (line.Length > 0 && line.Length + 1 + word.Length > ToolTipLineLength) lines.Add(word);
                else lines[lines.Count - 1] = line.Length == 0 ? word : line + " " + word;
            }

            return string.Join("\n", lines.Where(line => line.Length > 0));
        }

        /// <summary>The columns showing approval data (not the spacer or the hidden friendly-values columns).</summary>
        private IEnumerable<DataGridViewColumn> DataColumns() => ApprovalGridView.Columns.Cast<DataGridViewColumn>().Where(IsDataColumn);

        // ---------------------------------------------------------------- friendly values

        /// <summary>Whether the bound table has friendly values for this column (so its header gets a switch icon).</summary>
        private bool HasFriendlyValues(DataGridViewColumn column) => ApprovalGridView.DataSource is DataTable table && table.Columns.Contains(column.Name + ApprovalColumnValues.FriendlySuffix);

        private static bool IsFriendlyValuesColumn(DataGridViewColumn column) => column.Name.EndsWith(ApprovalColumnValues.FriendlySuffix, StringComparison.Ordinal);

        /// <summary>The table column a switchable column is bound to: the friendly values unless it was switched.</summary>
        private string ValuesPropertyName(DataGridViewColumn column) => columnsShowingStoredValues.Contains(column.Name) ? column.Name : column.Name + ApprovalColumnValues.FriendlySuffix;

        /// <summary>Swaps one column between friendly and stored values, keeping its width and re-applying its sort.</summary>
        private void ToggleFriendlyValues(DataGridViewColumn column)
        {
            if (!columnsShowingStoredValues.Remove(column.Name)) columnsShowingStoredValues.Add(column.Name);
            var (sortedColumn, sortOrder) = (ApprovalGridView.SortedColumn, ApprovalGridView.SortOrder);
            TranslateFilter(column, column.DataPropertyName, ValuesPropertyName(column));
            column.DataPropertyName = ValuesPropertyName(column);
            ApplyFilters();
            if (sortedColumn == column && sortOrder != SortOrder.None) ApprovalGridView.Sort(column, sortOrder == SortOrder.Ascending ? ListSortDirection.Ascending : ListSortDirection.Descending);
            ApprovalGridView.InvalidateColumn(column.Index);
        }

        /// <summary>
        /// Header clicks on data columns: the filter icon opens the column's filter menu, the switch icon swaps its values,
        /// and anywhere else sorts the column (ascending, then descending).
        /// </summary>
        private void ApprovalGridView_ColumnHeaderMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            var column = e.Button == MouseButtons.Left && e.ColumnIndex >= 0 ? ApprovalGridView.Columns[e.ColumnIndex] : null;
            if (column == null || !IsDataColumn(column)) return;
            if (IsOverHeaderIcon(FilterIconBounds(column, HeaderCell(column)), e.Location)) ShowFilterMenu(column);
            else if (IsOverValueToggle(column, e.Location)) ToggleFriendlyValues(column);
            else ApprovalGridView.Sort(column, ApprovalGridView.SortedColumn == column && ApprovalGridView.SortOrder == SortOrder.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending);
        }

        private bool IsOverValueToggle(DataGridViewColumn column, Point location) => HasFriendlyValues(column) && IsOverHeaderIcon(ValueToggleIconBounds(HeaderCell(column)), location);

        /// <summary>Shows a hand pointer over a header's filter or switch icon.</summary>
        private void ApprovalGridView_CellMouseMove(object sender, DataGridViewCellMouseEventArgs e)
        {
            var column = e.RowIndex == -1 && e.ColumnIndex >= 0 ? ApprovalGridView.Columns[e.ColumnIndex] : null;
            ShowHandCursor(column != null && IsDataColumn(column) && (IsOverHeaderIcon(FilterIconBounds(column, HeaderCell(column)), e.Location) || IsOverValueToggle(column, e.Location)));
        }

        private void ApprovalGridView_CellMouseLeave(object sender, DataGridViewCellEventArgs e) => ShowHandCursor(false);

        private void ShowHandCursor(bool show)
        {
            if (show != handCursorShown) ApprovalGridView.Cursor = (handCursorShown = show) ? Cursors.Hand : Cursors.Default;
        }

        /// <summary>A column's header cell with its top-left corner at (0, 0), matching header mouse-event coordinates.</summary>
        private Rectangle HeaderCell(DataGridViewColumn column) => new Rectangle(0, 0, column.Width, ApprovalGridView.ColumnHeadersHeight);

        /// <summary>Whether <paramref name="location"/> (relative to the header cell) is on <paramref name="icon"/>, give or take 2 pixels.</summary>
        private static bool IsOverHeaderIcon(Rectangle icon, Point location)
        {
            icon.Inflate(2, 2);
            return icon.Contains(location);
        }

        /// <summary>The switch icon sits just left of the filter icon.</summary>
        private static Rectangle ValueToggleIconBounds(Rectangle cellBounds) => new Rectangle(cellBounds.Right - HeaderHorizontalPadding - SortGlyphSpace - FilterIconSpace - ValueToggleIconSize,
            cellBounds.Y + (cellBounds.Height - ValueToggleIconSize) / 2, ValueToggleIconSize, ValueToggleIconSize);

        private void DrawValueToggle(Graphics graphics, DataGridViewColumn column, Rectangle cellBounds, Color foreColor)
        {
            var bounds = ValueToggleIconBounds(cellBounds);
            var showingStored = columnsShowingStoredValues.Contains(column.Name);
            var color = showingStored ? SystemColors.Highlight : foreColor;
            var icon = showingStored ? valueToggleIconActive ?? (valueToggleIconActive = SymbolIcons.Create(SymbolIcons.Switch, ValueToggleIconSize, color))
                : valueToggleIcon ?? (valueToggleIcon = SymbolIcons.Create(SymbolIcons.Switch, ValueToggleIconSize, color));
            if (icon != null) graphics.DrawImage(icon, bounds);
            else TextRenderer.DrawText(graphics, "⇄", column.HeaderCell.InheritedStyle.Font, bounds, color, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }

        // ---------------------------------------------------------------- header layout and painting

        /// <summary>
        /// Re-fits the header height after a column is resized, once the grid has finished its own layout (it does not allow
        /// the header height to change while it is re-fitting the spacer column).
        /// </summary>
        private void ApprovalGridView_ColumnWidthChanged(object sender, DataGridViewColumnEventArgs e)
        {
            if (e.Column.Name == SpacerColumnName || headerFitPending || !IsHandleCreated) return;
            headerFitPending = true;
            BeginInvoke(new Action(() =>
            {
                headerFitPending = false;
                FitHeaderHeight();
            }));
        }

        /// <summary>Draws the header text wrapped to the column width instead of cut off, plus the filter and switch icons.</summary>
        private void ApprovalGridView_CellPainting(object sender, DataGridViewCellPaintingEventArgs e)
        {
            if (e.ColumnIndex < 0 || PaintSelectColumn(e)) return;
            var column = ApprovalGridView.Columns[e.ColumnIndex];
            if (e.RowIndex >= 0 && column.Name == SpacerColumnName)
            {
                // Spacer cells are drawn as plain background, so the spacer looks like empty space rather than a column.
                using (var background = new SolidBrush(ApprovalGridView.BackgroundColor)) e.Graphics.FillRectangle(background, e.CellBounds);
            }
            else if (e.RowIndex == -1)
            {
                var textBounds = HeaderTextBounds(column, e.CellBounds);
                e.Paint(e.CellBounds, DataGridViewPaintParts.All & ~DataGridViewPaintParts.ContentForeground);
                TextRenderer.DrawText(e.Graphics, WrapHeaderText(column.HeaderText, e.CellStyle.Font, textBounds.Width), e.CellStyle.Font, textBounds, e.CellStyle.ForeColor, HeaderTextFlags);
                if (IsDataColumn(column)) DrawFilterIcon(e.Graphics, column, e.CellBounds, e.CellStyle.ForeColor);
                if (HasFriendlyValues(column)) DrawValueToggle(e.Graphics, column, e.CellBounds, e.CellStyle.ForeColor);
            }
            else return;
            e.Handled = true;
        }

        /// <summary>Makes the header row tall enough for the longest wrapped header, and no shorter than a single line.</summary>
        private void FitHeaderHeight()
        {
            var tallestText = ApprovalGridView.Columns.Cast<DataGridViewColumn>().Where(column => column.Visible && column.Name != SelectColumnName).Select(column =>
            {
                var font = column.HeaderCell.InheritedStyle.Font;
                return TextRenderer.MeasureText(WrapHeaderText(column.HeaderText, font, HeaderTextBounds(column, new Rectangle(0, 0, column.Width, 0)).Width), font, Size.Empty, HeaderTextFlags).Height;
            }).DefaultIfEmpty(0).Max();
            var minimum = Math.Max((ApprovalGridView.ColumnHeadersDefaultCellStyle.Font ?? ApprovalGridView.Font).Height, ValueToggleIconSize) + 2 * HeaderVerticalPadding;
            var height = Math.Max(minimum, tallestText + 2 * HeaderVerticalPadding);
            if (ApprovalGridView.ColumnHeadersHeight != height) ApprovalGridView.ColumnHeadersHeight = height;
        }

        /// <summary>Header width not available for text: padding, the sort arrow, the filter icon and the switch icon (if any).</summary>
        private int HeaderNonTextWidth(DataGridViewColumn column) => 2 * HeaderHorizontalPadding + column.HeaderCell.InheritedStyle.Padding.Horizontal
            + (column.SortMode == DataGridViewColumnSortMode.NotSortable ? 0 : SortGlyphSpace) + (IsDataColumn(column) ? FilterIconSpace : 0) + (HasFriendlyValues(column) ? ValueToggleIconSpace : 0);

        private Rectangle HeaderTextBounds(DataGridViewColumn column, Rectangle cellBounds)
        {
            var padding = column.HeaderCell.InheritedStyle.Padding;
            return new Rectangle(cellBounds.X + HeaderHorizontalPadding + padding.Left, cellBounds.Y + HeaderVerticalPadding + padding.Top,
                Math.Max(1, cellBounds.Width - HeaderNonTextWidth(column)), Math.Max(1, cellBounds.Height - 2 * HeaderVerticalPadding - padding.Vertical));
        }

        /// <summary>
        /// Splits <paramref name="text"/> into lines no wider than <paramref name="maxWidth"/>, breaking after underscores and
        /// spaces where possible, and inside a word only when that word alone is wider than the column.
        /// </summary>
        internal static string WrapHeaderText(string text, Font font, int maxWidth)
        {
            if (string.IsNullOrEmpty(text) || maxWidth <= 0) return text;
            int Measure(string line) => TextRenderer.MeasureText(line, font, Size.Empty, HeaderTextFlags).Width;
            var lines = new List<string>();
            var current = string.Empty;
            foreach (var piece in Regex.Split(text, "(?<=[_ ])").Where(piece => piece.Length > 0))
            {
                if (current.Length > 0 && Measure((current + piece).TrimEnd()) > maxWidth)
                {
                    lines.Add(current.TrimEnd());
                    current = string.Empty;
                }

                current += piece;
                while (current.Length > 1 && Measure(current.TrimEnd()) > maxWidth) // a piece wider than the column: break it between characters
                {
                    var fit = current.Length - 1;
                    while (fit > 1 && Measure(current.Substring(0, fit)) > maxWidth) fit--;
                    lines.Add(current.Substring(0, fit));
                    current = current.Substring(fit);
                }
            }

            if (current.Trim().Length > 0) lines.Add(current.TrimEnd());
            return string.Join("\n", lines);
        }
    }
}
