using System;
using System.Collections.Generic;
using System.Linq;

namespace NetOfd.Layout.Edit;

/// <summary>
/// 表格结构编辑：对 <see cref="Table"/> 的行列与跨区（合并单元格）进行操作。
/// <para>
/// 设计为直接修改传入的 <see cref="Table"/> 实例（与 <c>Table.AddCell</c> 同源），
/// 保持 <see cref="Table.RowCount"/>/<see cref="Table.ColumnCount"/>/<see cref="Table.ColumnWidths"/>
/// 与 <see cref="Table.Cells"/> 的坐标/跨距一致性，避免后续 <c>OFDDoc.RenderTable</c> 出现越界或重叠。
/// </para>
/// <para>对应 Go <c>ofdgo_editor_table.go</c> 的 InsertRow/DeleteRows/InsertColumn/DeleteColumns/
/// MergeCells/SplitCell/ResizeColumn 语义。</para>
/// </summary>
public static class TableEditor
{
    /// <summary>在 <paramref name="rowIndex"/> 处插入一行，原该行及之后的行整体下移。</summary>
    public static Table InsertRow(Table table, int rowIndex)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (rowIndex < 0 || rowIndex > table.RowCount)
            throw new ArgumentOutOfRangeException(nameof(rowIndex));

        foreach (var cell in table.Cells)
        {
            if (cell.RowIndex >= rowIndex)
                cell.RowIndex++;
            else if (cell.RowSpan > 1 && cell.RowIndex + cell.RowSpan > rowIndex)
                cell.RowSpan++;
        }
        table.RowCount++;
        return table;
    }

    /// <summary>删除一行并下移其后的行；被删行内的单元格一并移除，跨该行的单元格缩小跨距或整体删除。</summary>
    public static Table DeleteRow(Table table, int rowIndex)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (rowIndex < 0 || rowIndex >= table.RowCount)
            throw new ArgumentOutOfRangeException(nameof(rowIndex));
        if (table.RowCount == 1)
            throw new InvalidOperationException("表格至少保留一行");

        for (int i = table.Cells.Count - 1; i >= 0; i--)
        {
            var cell = table.Cells[i];
            if (cell.RowIndex == rowIndex && cell.RowSpan == 1)
            {
                table.Cells.RemoveAt(i);
                continue;
            }
            if (cell.RowIndex == rowIndex) // 跨该行的合并格：起点下移并缩小跨度
            {
                cell.RowIndex++;
                cell.RowSpan--;
            }
            else if (cell.RowIndex < rowIndex && cell.RowIndex + cell.RowSpan > rowIndex)
                cell.RowSpan--;
            else if (cell.RowIndex > rowIndex)
                cell.RowIndex--;
        }
        table.RowCount--;
        return table;
    }

    /// <summary>在 <paramref name="columnIndex"/> 处插入一列，原该列及之后的列整体右移。</summary>
    public static Table InsertColumn(Table table, int columnIndex)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (columnIndex < 0 || columnIndex > table.ColumnCount)
            throw new ArgumentOutOfRangeException(nameof(columnIndex));

        foreach (var cell in table.Cells)
        {
            if (cell.ColumnIndex >= columnIndex)
                cell.ColumnIndex++;
            else if (cell.ColumnSpan > 1 && cell.ColumnIndex + cell.ColumnSpan > columnIndex)
                cell.ColumnSpan++;
        }
        var widths = table.ColumnWidths;
        if (widths is not null && widths.Length == table.ColumnCount)
        {
            var next = new double[table.ColumnCount + 1];
            double avg = columnIndex < widths.Length ? widths[columnIndex] : widths[^1];
            Array.Copy(widths, 0, next, 0, columnIndex);
            next[columnIndex] = avg;
            Array.Copy(widths, columnIndex, next, columnIndex + 1, widths.Length - columnIndex);
            table.ColumnWidths = next;
        }
        table.ColumnCount++;
        return table;
    }

    /// <summary>删除一列并左移其后的列；被删列内的单元格一并移除，跨该列的单元格缩小跨距或整体删除。</summary>
    public static Table DeleteColumn(Table table, int columnIndex)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (columnIndex < 0 || columnIndex >= table.ColumnCount)
            throw new ArgumentOutOfRangeException(nameof(columnIndex));
        if (table.ColumnCount == 1)
            throw new InvalidOperationException("表格至少保留一列");

        for (int i = table.Cells.Count - 1; i >= 0; i--)
        {
            var cell = table.Cells[i];
            if (cell.ColumnIndex == columnIndex && cell.ColumnSpan == 1)
            {
                table.Cells.RemoveAt(i);
                continue;
            }
            if (cell.ColumnIndex == columnIndex) // 跨该列的合并格：起点右移并缩小跨度
            {
                cell.ColumnIndex++;
                cell.ColumnSpan--;
            }
            else if (cell.ColumnIndex < columnIndex && cell.ColumnIndex + cell.ColumnSpan > columnIndex)
                cell.ColumnSpan--;
            else if (cell.ColumnIndex > columnIndex)
                cell.ColumnIndex--;
        }
        var widths = table.ColumnWidths;
        if (widths is not null && widths.Length == table.ColumnCount)
        {
            var next = new double[table.ColumnCount - 1];
            Array.Copy(widths, 0, next, 0, columnIndex);
            Array.Copy(widths, columnIndex + 1, next, columnIndex, next.Length - columnIndex);
            table.ColumnWidths = next;
        }
        table.ColumnCount--;
        return table;
    }

    /// <summary>
    /// 合并矩形区域 <c>[row, row+rowCount) × [col, col+columnCount)</c> 为一个单元格。
    /// 区域内原有单元格内容合并到左上角首个单元格（以 " " 连接），其余移除；
    /// 区域内若存在跨出该区域的单元格则拒绝合并（抛 <see cref="InvalidOperationException"/>）。
    /// </summary>
    public static Table MergeCells(Table table, int row, int col, int rowCount, int columnCount)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (row < 0 || col < 0 || rowCount < 1 || columnCount < 1 ||
            row + rowCount > table.RowCount || col + columnCount > table.ColumnCount)
            throw new ArgumentOutOfRangeException(nameof(rowCount));
        if (rowCount == 1 && columnCount == 1)
            throw new ArgumentException("合并区域至少包含两个单元格", nameof(rowCount));

        int endRow = row + rowCount, endCol = col + columnCount;
        var inside = new List<TableCell>();
        for (int i = table.Cells.Count - 1; i >= 0; i--)
        {
            var c = table.Cells[i];
            int cr1 = c.RowIndex + Math.Max(1, c.RowSpan);
            int cc1 = c.ColumnIndex + Math.Max(1, c.ColumnSpan);
            if (c.RowIndex >= endRow || cr1 <= row || c.ColumnIndex >= endCol || cc1 <= col)
                continue;
            if (c.RowIndex < row || cr1 > endRow || c.ColumnIndex < col || cc1 > endCol)
                throw new InvalidOperationException("合并区域内存在跨出边界的合并单元格");
            inside.Add(c);
        }
        if (inside.Count == 0) return table;

        // 保持左上角格作为合并结果，内容按原顺序（行优先）拼接
        var ordered = inside.OrderBy(c => c.RowIndex).ThenBy(c => c.ColumnIndex).ToList();
        var anchor = ordered[0];
        anchor.RowIndex = row;
        anchor.ColumnIndex = col;
        anchor.RowSpan = rowCount;
        anchor.ColumnSpan = columnCount;
        var text = string.Join(" ", ordered.Select(c => c.Content).Where(t => !string.IsNullOrWhiteSpace(t)));
        if (!string.IsNullOrEmpty(text)) anchor.Content = text;
        foreach (var c in ordered.Skip(1))
            table.Cells.Remove(c);
        return table;
    }

    /// <summary>
    /// 拆分由 <see cref="MergeCells"/> 产生的合并单元格：还原为 rowSpan×colSpan 个普通单元格，
    /// 原内容留在左上角格，其余格内容为空。对非合并格（RowSpan=1 且 ColumnSpan=1）为幂等空操作。
    /// </summary>
    public static Table SplitCell(Table table, int row, int col)
    {
        ArgumentNullException.ThrowIfNull(table);
        var cell = table.Cells.FirstOrDefault(c => c.RowIndex == row && c.ColumnIndex == col)
            ?? throw new ArgumentOutOfRangeException(nameof(row), "指定位置没有单元格");
        int rs = Math.Max(1, cell.RowSpan), cs = Math.Max(1, cell.ColumnSpan);
        if (rs == 1 && cs == 1) return table;
        if (row + rs > table.RowCount || col + cs > table.ColumnCount)
            throw new InvalidOperationException("单元格跨距超出表格范围");

        var content = cell.Content;
        string? bg = cell.BackgroundColor;
        cell.RowSpan = 1;
        cell.ColumnSpan = 1;
        for (int dr = 0; dr < rs; dr++)
            for (int dc = 0; dc < cs; dc++)
            {
                if (dr == 0 && dc == 0) continue;
                table.Cells.Add(new TableCell
                {
                    RowIndex = row + dr,
                    ColumnIndex = col + dc,
                    BackgroundColor = bg,
                    Content = null
                });
            }
        return table;
    }

    /// <summary>设置指定列宽（mm）；写入 <see cref="Table.ColumnWidths"/>，渲染时按总和归一化。</summary>
    public static Table ResizeColumn(Table table, int columnIndex, double widthMm)
    {
        ArgumentNullException.ThrowIfNull(table);
        if (columnIndex < 0 || columnIndex >= table.ColumnCount)
            throw new ArgumentOutOfRangeException(nameof(columnIndex));
        if (double.IsNaN(widthMm) || double.IsInfinity(widthMm) || widthMm <= 0)
            throw new ArgumentOutOfRangeException(nameof(widthMm));

        var widths = table.ColumnWidths;
        if (widths is null || widths.Length != table.ColumnCount)
        {
            widths = new double[table.ColumnCount];
            double initial = (table.Width ?? 190) / table.ColumnCount;
            Array.Fill(widths, initial);
        }
        widths[columnIndex] = widthMm;
        table.ColumnWidths = widths;
        return table;
    }

    /// <summary>获取指定网格位置的单元格（含合并区覆盖格返回其左上角所有者）。</summary>
    public static TableCell? GetCell(Table table, int row, int col)
    {
        ArgumentNullException.ThrowIfNull(table);
        // 先精确匹配左上角，再匹配合并覆盖区
        var exact = table.Cells.FirstOrDefault(c => c.RowIndex == row && c.ColumnIndex == col);
        if (exact is not null) return exact;
        return table.Cells.FirstOrDefault(c =>
            row >= c.RowIndex && row < c.RowIndex + Math.Max(1, c.RowSpan) &&
            col >= c.ColumnIndex && col < c.ColumnIndex + Math.Max(1, c.ColumnSpan));
    }
}
