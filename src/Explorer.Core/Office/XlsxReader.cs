using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Explorer.Core.Office;

/// <summary>What a cell's number format says the value is, which decides how it reads.</summary>
public enum XlsxNumberKind
{
    /// <summary>A plain number, or anything we do not recognise.</summary>
    General,

    /// <summary>A date.</summary>
    Date,

    /// <summary>A time of day, or an elapsed time.</summary>
    Time,

    /// <summary>Both.</summary>
    DateTime,
}

/// <summary>One cell, already turned into the text to show.</summary>
/// <param name="Text">What to draw; empty for a cell with no value.</param>
/// <param name="IsNumber">A number, date or percentage -- shown right-aligned, as a spreadsheet does.</param>
public readonly record struct XlsxCell(string Text, bool IsNumber)
{
    public static readonly XlsxCell Empty = new(string.Empty, false);

    public bool IsEmpty => Text.Length == 0;
}

/// <summary>One row that had something in it, with the worksheet row number it came from.</summary>
/// <param name="Number">The 1-based row number the sheet itself uses.</param>
/// <param name="Cells">One entry per column of the sheet's span, blank where the cell was empty.</param>
public sealed record XlsxRow(int Number, XlsxCell[] Cells);

/// <summary>One worksheet, cut down to the part worth showing.</summary>
public sealed class XlsxSheet
{
    /// <summary>The name on the tab.</summary>
    public required string Name { get; init; }

    /// <summary>The leftmost column that had anything in it; A is 0.</summary>
    public required int FirstColumn { get; init; }

    /// <summary>The rows that had something in them, in sheet order. A gap shows in the numbers.</summary>
    public required IReadOnlyList<XlsxRow> Rows { get; init; }

    /// <summary>True when the sheet has more rows than the limit, so the rest were left out.</summary>
    public bool RowsTruncated { get; init; }

    /// <summary>True when the sheet is wider than the limit, so the right-hand columns were left out.</summary>
    public bool ColumnsTruncated { get; init; }

    public int ColumnCount => Rows.Count == 0 ? 0 : Rows[0].Cells.Length;

    public bool IsEmpty => Rows.Count == 0;

    /// <summary>The spreadsheet letter of the column at <paramref name="index"/> of a row's cells.</summary>
    public string ColumnName(int index) => XlsxReader.ColumnName(FirstColumn + index);

    /// <summary>The span these rows cover, written the way a spreadsheet does: "A1:D4".</summary>
    public string Range => IsEmpty
        ? string.Empty
        : $"{ColumnName(0)}{Rows[0].Number}:{ColumnName(ColumnCount - 1)}{Rows[^1].Number}";
}

/// <summary>A workbook as the preview needs it: the visible sheets, each already read.</summary>
public sealed class XlsxWorkbook
{
    public required string Path { get; init; }

    /// <summary>The sheets in tab order, hidden ones left out.</summary>
    public required IReadOnlyList<XlsxSheet> Sheets { get; init; }

    /// <summary>
    /// Which sheet to show first: the tab Excel was last on, so the preview opens where
    /// the file would. 0 when the workbook does not say, or says a hidden sheet.
    /// </summary>
    public int ActiveSheet { get; init; }

    /// <summary>True when there were more sheets than the limit.</summary>
    public bool Truncated { get; init; }

    public bool IsEmpty => Sheets.Count == 0 || Sheets.All(s => s.IsEmpty);
}

/// <summary>
/// Reads the values out of an .xlsx or .xlsm workbook without Excel, or anything else,
/// installed.
/// </summary>
/// <remarks>
/// <para>
/// A workbook of that generation is a zip of XML parts (OOXML), so <see cref="ZipArchive"/>
/// and <see cref="XmlReader"/> -- both in the framework -- are the whole dependency list.
/// That is the point: the Office preview handler runs inside the user's own EXCEL.EXE, so
/// on a PC without Excel there is no handler at all and Quick Look had nothing to show.
/// </para>
/// <para>
/// What this does <i>not</i> do is render a workbook: no fonts, colours, borders, merged
/// cells, column widths, charts or images. It reads values and the one piece of formatting
/// that changes what a value means -- the number format, which is what tells 46095 from a
/// date. Where a real handler exists it is still the richer preview, and the window
/// prefers it unless the user chooses otherwise.
/// </para>
/// <para>
/// The older .xls (BIFF8) and .xlsb (BIFF12) are not zipped XML and are not read here.
/// </para>
/// <para>
/// Nothing in here trusts the file: a part that is missing, truncated or not XML at all
/// makes <see cref="Read"/> return null, and the caller falls back to its plain preview.
/// </para>
/// </remarks>
public static class XlsxReader
{
    /// <summary>Rows per sheet the preview reads at most.</summary>
    public const int MaxRows = 500;

    /// <summary>Columns per sheet the preview reads at most.</summary>
    public const int MaxColumns = 64;

    /// <summary>Sheets the preview reads at most.</summary>
    public const int MaxSheets = 24;

    private const string MainNs = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationshipNs = "http://schemas.openxmlformats.org/package/2006/relationships";

    private static readonly string[] Extensions = [".xlsx", ".xlsm"];

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
        IgnoreWhitespace = false,   // a shared string may be " ", which matters
        CloseInput = true,
    };

    /// <summary>True when the extension is one this reader handles.</summary>
    public static bool CanRead(string path) =>
        Extensions.Contains(System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads <paramref name="path"/> off the UI thread.</summary>
    public static Task<XlsxWorkbook?> ReadAsync(string path, int maxRows = MaxRows,
        int maxColumns = MaxColumns, int maxSheets = MaxSheets) =>
        Task.Run(() => Read(path, maxRows, maxColumns, maxSheets));

    /// <summary>
    /// Reads the workbook, or returns null when the file is not one this can read.
    /// </summary>
    public static XlsxWorkbook? Read(string path, int maxRows = MaxRows,
        int maxColumns = MaxColumns, int maxSheets = MaxSheets)
    {
        try
        {
            // FileShare.ReadWrite: the workbook may well be open in Excel at the same time,
            // and a preview must not be the reason a save fails.
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var zip = new ZipArchive(file, ZipArchiveMode.Read);

            string workbookPart = FindWorkbookPart(zip) ?? "xl/workbook.xml";
            var rels = ReadRelationships(zip, RelsPathFor(workbookPart), FolderOf(workbookPart));
            var (sheets, date1904, active) = ReadSheetList(zip, workbookPart);
            if (sheets.Count == 0) return null;

            var (kinds, formats) = ReadStyles(zip, rels);

            var raw = new List<RawSheet>();
            bool truncated = false;
            int sharedWanted = 0;

            foreach ((string name, string relationshipId) in sheets)
            {
                if (raw.Count >= maxSheets) { truncated = true; break; }
                if (!rels.TryGetValue(relationshipId, out string? part)) continue;

                RawSheet? sheet = ReadSheet(zip, part, name, kinds, formats, date1904,
                    maxRows, maxColumns);
                if (sheet is null) continue;

                raw.Add(sheet);
                sharedWanted = Math.Max(sharedWanted, sheet.MaxShared + 1);
            }

            if (raw.Count == 0) return null;

            // Only now, and only as far as the rows actually reach: the table belongs to
            // the whole workbook, so a sheet of 20,000 rows carries 20,000 strings even
            // when the preview stops at 500.
            string[] shared = ReadSharedStrings(zip, rels, sharedWanted);

            return new XlsxWorkbook
            {
                Path = path,
                Sheets = raw.Select(sheet => Resolve(sheet, shared)).ToArray(),
                ActiveSheet = active < raw.Count ? active : 0,
                Truncated = truncated,
            };
        }
        catch (Exception e) when (e is IOException or InvalidDataException or XmlException
            or UnauthorizedAccessException or NotSupportedException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>The spreadsheet letter for a 0-based column index: 0 is A, 26 is AA.</summary>
    public static string ColumnName(int index)
    {
        if (index < 0) return string.Empty;

        var name = new StringBuilder(3);
        for (int value = index; ;)
        {
            name.Insert(0, (char)('A' + value % 26));
            value = value / 26 - 1;
            if (value < 0) break;
        }

        return name.ToString();
    }

    /// <summary>The 0-based column index in a cell reference such as "AB12"; -1 when there is none.</summary>
    public static int ColumnOf(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return -1;

        int column = 0, letters = 0;
        foreach (char c in reference)
        {
            char upper = char.ToUpperInvariant(c);
            if (upper is < 'A' or > 'Z') break;
            column = column * 26 + (upper - 'A' + 1);
            if (++letters > 3) return -1;
        }

        return letters == 0 ? -1 : column - 1;
    }

    // ---- package plumbing ---------------------------------------------------------

    private static ZipArchiveEntry? Part(ZipArchive zip, string name) =>
        zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(
            e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));

    private static string FolderOf(string part)
    {
        int slash = part.LastIndexOf('/');
        return slash < 0 ? string.Empty : part[..(slash + 1)];
    }

    private static string RelsPathFor(string part)
    {
        string folder = FolderOf(part);
        return folder + "_rels/" + part[folder.Length..] + ".rels";
    }

    /// <summary>Resolves a relationship target, which may be rooted, relative, or walk up.</summary>
    private static string Resolve(string folder, string target)
    {
        if (target.StartsWith('/')) return target[1..];

        var parts = new List<string>((folder + target).Split('/', StringSplitOptions.RemoveEmptyEntries));
        for (int i = 0; i < parts.Count;)
        {
            if (parts[i] == ".") parts.RemoveAt(i);
            else if (parts[i] == ".." && i > 0) { parts.RemoveRange(i - 1, 2); i--; }
            else i++;
        }

        return string.Join('/', parts);
    }

    /// <summary>
    /// The workbook part, taken from the package relationships rather than assumed to be
    /// xl/workbook.xml -- which is Excel's own layout, not the format's rule.
    /// </summary>
    private static string? FindWorkbookPart(ZipArchive zip)
    {
        if (Part(zip, "_rels/.rels") is not { } entry) return null;

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, ReaderSettings);
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship" &&
                reader.NamespaceURI == PackageRelationshipNs)
            {
                string? type = reader.GetAttribute("Type");
                string? target = reader.GetAttribute("Target");
                if (target is not null && type is not null &&
                    type.EndsWith("/officeDocument", StringComparison.Ordinal))
                {
                    return Resolve(string.Empty, target);
                }
            }

            reader.Read();
        }

        return null;
    }

    private static Dictionary<string, string> ReadRelationships(ZipArchive zip, string relsPart, string folder)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Part(zip, relsPart) is not { } entry) return map;

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, ReaderSettings);
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship")
            {
                string? id = reader.GetAttribute("Id");
                string? target = reader.GetAttribute("Target");
                string? mode = reader.GetAttribute("TargetMode");
                if (id is not null && target is not null &&
                    !string.Equals(mode, "External", StringComparison.OrdinalIgnoreCase))
                {
                    map[id] = Resolve(folder, target);
                }
            }

            reader.Read();
        }

        return map;
    }

    /// <summary>
    /// The sheets in tab order with the relationship each one points at, and whether the
    /// workbook counts days from 1904.
    /// </summary>
    /// <remarks>
    /// Tab order, relationship id and part number are three different things: a workbook
    /// whose second tab was made first keeps that tab in worksheets/sheet1.xml. Only the
    /// r:id leads to the right part.
    /// </remarks>
    private static (List<(string Name, string RelationshipId)> Sheets, bool Date1904, int Active)
        ReadSheetList(ZipArchive zip, string workbookPart)
    {
        var sheets = new List<(string, string)>();
        bool date1904 = false;
        int activeTab = 0, all = 0, active = 0;
        if (Part(zip, workbookPart) is not { } entry) return (sheets, false, 0);

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, ReaderSettings);
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == MainNs)
            {
                switch (reader.LocalName)
                {
                    case "workbookPr":
                        string? flag = reader.GetAttribute("date1904");
                        date1904 = flag is "1" or "true";
                        break;

                    case "workbookView":
                        int.TryParse(reader.GetAttribute("activeTab"), out activeTab);
                        break;

                    case "sheet":
                        string? name = reader.GetAttribute("name");
                        string? id = reader.GetAttribute("id", RelationshipNs);
                        string? state = reader.GetAttribute("state");
                        bool hidden = state is not null &&
                            !string.Equals(state, "visible", StringComparison.OrdinalIgnoreCase);

                        // activeTab counts the hidden sheets too, so the match is made
                        // against the position in the file, not in the list being built.
                        if (name is not null && id is not null && !hidden)
                        {
                            if (all == activeTab) active = sheets.Count;
                            sheets.Add((name, id));
                        }

                        all++;
                        break;
                }
            }

            reader.Read();
        }

        return (sheets, date1904, active);
    }

    /// <summary>
    /// The first <paramref name="count"/> entries of the shared string table, which is
    /// as many as the rows being shown refer to.
    /// </summary>
    private static string[] ReadSharedStrings(ZipArchive zip, Dictionary<string, string> rels, int count)
    {
        if (count <= 0) return [];

        string? part = rels.Values.FirstOrDefault(
            p => p.EndsWith("sharedStrings.xml", StringComparison.OrdinalIgnoreCase));
        if (part is null || Part(zip, part) is not { } entry) return [];

        var strings = new List<string>(Math.Min(count, 4096));
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, ReaderSettings);
        while (!reader.EOF && strings.Count < count)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si" &&
                reader.NamespaceURI == MainNs)
            {
                strings.Add(ReadRichText(reader));
                continue;
            }

            reader.Read();
        }

        return strings.ToArray();
    }

    /// <summary>
    /// The text of an &lt;si&gt; or &lt;is&gt;: every run's text joined, with the phonetic
    /// hints left out.
    /// </summary>
    /// <remarks>
    /// A workbook typed on a Korean or Japanese PC carries &lt;rPh&gt; inside the string --
    /// the reading of the characters, which Excel shows above them and not in the cell.
    /// Taking every &lt;t&gt; would append it to the value.
    /// </remarks>
    private static string ReadRichText(XmlReader reader)
    {
        var text = new StringBuilder();
        using var sub = reader.ReadSubtree();
        sub.Read();   // the si/is element itself

        while (!sub.EOF)
        {
            if (sub.NodeType == XmlNodeType.Element)
            {
                if (sub.LocalName is "rPh" or "phoneticPr") { sub.Skip(); continue; }
                if (sub.LocalName == "t") { text.Append(sub.ReadElementContentAsString()); continue; }
            }

            sub.Read();
        }

        return text.ToString();
    }

    /// <summary>
    /// What each cell format means and how to print it, indexed the way a cell's <c>s</c>
    /// attribute indexes <c>cellXfs</c>.
    /// </summary>
    private static (XlsxNumberKind[] Kinds, string?[] Formats) ReadStyles(
        ZipArchive zip, Dictionary<string, string> rels)
    {
        string? part = rels.Values.FirstOrDefault(
            p => p.EndsWith("styles.xml", StringComparison.OrdinalIgnoreCase));
        if (part is null || Part(zip, part) is not { } entry) return ([], []);

        var custom = new Dictionary<int, string>();
        var formats = new List<int>();
        bool inCellXfs = false;

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, ReaderSettings);
        while (!reader.EOF)
        {
            if (reader.NodeType == XmlNodeType.Element && reader.NamespaceURI == MainNs)
            {
                switch (reader.LocalName)
                {
                    case "numFmt":
                        if (int.TryParse(reader.GetAttribute("numFmtId"), out int id) &&
                            reader.GetAttribute("formatCode") is { } code)
                        {
                            custom[id] = code;
                        }

                        break;

                    // cellStyleXfs holds the named styles and is indexed by xfId; only
                    // cellXfs is indexed by a cell's s.
                    case "cellXfs":
                        inCellXfs = true;
                        break;

                    case "xf" when inCellXfs:
                        formats.Add(int.TryParse(reader.GetAttribute("numFmtId"), out int used) ? used : 0);
                        break;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "cellXfs")
            {
                inCellXfs = false;
            }

            reader.Read();
        }

        var kinds = new XlsxNumberKind[formats.Count];
        var printed = new string?[formats.Count];
        for (int i = 0; i < formats.Count; i++)
        {
            int numFmtId = formats[i];
            string? code = custom.TryGetValue(numFmtId, out string? formatCode)
                ? formatCode
                : BuiltinCode(numFmtId);

            kinds[i] = code is not null ? KindOfCode(code) : KindOfBuiltin(numFmtId);
            printed[i] = kinds[i] == XlsxNumberKind.General && code is not null
                ? NumericFormat(code)
                : null;
        }

        return (kinds, printed);
    }

    /// <summary>
    /// The numeric built-in formats, which a workbook refers to by id and never spells
    /// out -- so "0.00%" has to be known here or 15.36% prints as 15%.
    /// </summary>
    private static string? BuiltinCode(int id) => id switch
    {
        1 => "0",
        2 => "0.00",
        3 => "#,##0",
        4 => "#,##0.00",
        9 => "0%",
        10 => "0.00%",
        11 => "0.00E+00",
        37 or 38 => "#,##0;-#,##0",
        39 or 40 => "#,##0.00;-#,##0.00",
        48 => "##0.0E+0",
        _ => null,
    };

    /// <summary>
    /// The built-in formats that change what a value reads as. 27-36 and 50-58 are the
    /// East Asian date formats, which is what a Korean or Japanese Excel writes for a
    /// plain date.
    /// </summary>
    private static XlsxNumberKind KindOfBuiltin(int id) => id switch
    {
        14 or 15 or 16 or 17 => XlsxNumberKind.Date,
        18 or 19 or 20 or 21 => XlsxNumberKind.Time,
        22 => XlsxNumberKind.DateTime,
        45 or 46 or 47 => XlsxNumberKind.Time,
        >= 27 and <= 36 => XlsxNumberKind.Date,
        >= 50 and <= 58 => XlsxNumberKind.Date,
        _ => XlsxNumberKind.General,
    };

    /// <summary>
    /// What a custom format code means, judged on the placeholders left once the literals
    /// are out of the way: quoted text, escaped characters and the bracketed colour,
    /// locale and condition parts all say nothing about the value.
    /// </summary>
    private static XlsxNumberKind KindOfCode(string code)
    {
        var bare = new StringBuilder(code.Length);
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (c == '"') { while (++i < code.Length && code[i] != '"') { } continue; }
            if (c == '\\') { i++; continue; }
            if (c == '[') { while (++i < code.Length && code[i] != ']') { } continue; }
            bare.Append(c);
        }

        string placeholders = bare.ToString();
        bool date = placeholders.IndexOfAny(['y', 'Y', 'd', 'D']) >= 0;
        bool time = placeholders.Contains(':') || placeholders.IndexOfAny(['h', 'H']) >= 0;

        return (date, time) switch
        {
            (true, true) => XlsxNumberKind.DateTime,
            (true, false) => XlsxNumberKind.Date,
            (false, true) => XlsxNumberKind.Time,
            _ => XlsxNumberKind.General,
        };
    }

    /// <summary>
    /// The format code as something <see cref="double.ToString(string?, IFormatProvider?)"/>
    /// can print, or null when it is beyond this.
    /// </summary>
    /// <remarks>
    /// Excel writes a digit pattern with the same <c>#</c>, <c>0</c>, comma, point,
    /// <c>%</c> and section semicolons that .NET custom numeric formats use, and both
    /// multiply a percentage by a hundred and treat a comma before the point as a
    /// thousands scale. So a pattern made only of those can be handed straight over, and
    /// "#,##0.00" prints as Excel shows it with no format engine of our own. Width hints
    /// (<c>_x</c>), fills (<c>*x</c>) and the bracketed colour, locale and condition parts
    /// are presentation and come out; anything else -- quoted text, fractions, the
    /// <c>?</c> digit -- gives up and leaves the plain number.
    /// </remarks>
    private static string? NumericFormat(string code)
    {
        var bare = new StringBuilder(code.Length);
        for (int i = 0; i < code.Length; i++)
        {
            char c = code[i];
            if (c is '_' or '*') { i++; continue; }
            if (c == '[') { while (++i < code.Length && code[i] != ']') { } continue; }

            // .NET would need these re-escaped, and a wrong guess prints the pattern
            // itself into the cell.
            if (c is '"' or '\\' or '?' or '/' or '@' or '\'') return null;

            bare.Append(c);
        }

        // Excel allows a fourth section for text; .NET understands three.
        string[] sections = bare.ToString().Split(';');
        string format = string.Join(';', sections.Take(3));

        bool digits = false;
        foreach (char c in format)
        {
            if (c is '0' or '#') digits = true;
            else if (c is not (',' or '.' or '%' or ';' or '-' or ' ' or '+' or 'E' or 'e'
                or '₩' or '$' or '€' or '£' or '¥'))
            {
                return null;
            }
        }

        return digits ? format : null;
    }

    // ---- the sheet itself --------------------------------------------------------

    /// <summary>
    /// A cell as the worksheet gave it: either its text already, or an index into the
    /// shared string table, which is read afterwards.
    /// </summary>
    private readonly record struct RawCell(string Text, bool IsNumber, int Shared)
    {
        public static readonly RawCell Empty = new(string.Empty, false, -1);

        public bool IsEmpty => Shared < 0 && Text.Length == 0;
    }

    /// <summary>A sheet with its shared strings still to come.</summary>
    private sealed class RawSheet
    {
        public required string Name { get; init; }
        public required int FirstColumn { get; init; }
        public required List<(int Number, RawCell[] Cells)> Rows { get; init; }
        public bool RowsTruncated { get; init; }
        public bool ColumnsTruncated { get; init; }

        /// <summary>The largest shared string index these rows refer to, or -1.</summary>
        public int MaxShared { get; init; }
    }

    private static XlsxSheet Resolve(RawSheet raw, string[] shared)
    {
        var rows = new List<XlsxRow>(raw.Rows.Count);
        foreach ((int number, RawCell[] cells) in raw.Rows)
        {
            var line = new XlsxCell[cells.Length];
            for (int i = 0; i < cells.Length; i++)
            {
                RawCell cell = cells[i];
                line[i] = cell.Shared < 0
                    ? new XlsxCell(cell.Text, cell.IsNumber)
                    : cell.Shared < shared.Length
                        ? new XlsxCell(Clean(shared[cell.Shared]), false)
                        : XlsxCell.Empty;
            }

            rows.Add(new XlsxRow(number, line));
        }

        return new XlsxSheet
        {
            Name = raw.Name,
            FirstColumn = raw.FirstColumn,
            Rows = rows,
            RowsTruncated = raw.RowsTruncated,
            ColumnsTruncated = raw.ColumnsTruncated,
        };
    }

    private static RawSheet? ReadSheet(ZipArchive zip, string part, string name,
        XlsxNumberKind[] kinds, string?[] formats, bool date1904, int maxRows, int maxColumns)
    {
        if (Part(zip, part) is not { } entry) return null;

        var rows = new List<(int Number, Dictionary<int, RawCell> Cells)>();
        int firstColumn = int.MaxValue, lastColumn = -1;
        int maxShared = -1;
        bool rowsCut = false, columnsCut = false;
        int rowNumber = 0;

        using (var stream = entry.Open())
        using (var reader = XmlReader.Create(stream, ReaderSettings))
        {
            while (!reader.EOF)
            {
                if (reader.NodeType != XmlNodeType.Element || reader.NamespaceURI != MainNs)
                {
                    reader.Read();
                    continue;
                }

                if (reader.LocalName == "row")
                {
                    rowNumber = int.TryParse(reader.GetAttribute("r"), out int r) ? r : rowNumber + 1;
                    reader.Read();
                    continue;
                }

                if (reader.LocalName != "c")
                {
                    reader.Read();
                    continue;
                }

                int column = ColumnOf(reader.GetAttribute("r"));
                string? type = reader.GetAttribute("t");
                int style = int.TryParse(reader.GetAttribute("s"), out int s) ? s : -1;

                // Leaves the reader past the cell: ReadCell consumes it either way.
                RawCell cell = ReadCell(reader, type, style, kinds, formats, date1904);
                if (cell.IsEmpty || column < 0) continue;

                if (rows.Count == 0 || rows[^1].Number != rowNumber)
                {
                    if (rows.Count >= maxRows) { rowsCut = true; break; }
                    rows.Add((rowNumber, new Dictionary<int, RawCell>()));
                }

                if (column < firstColumn) firstColumn = column;
                if (column > lastColumn) lastColumn = column;
                if (cell.Shared > maxShared) maxShared = cell.Shared;
                rows[^1].Cells[column] = cell;
            }
        }

        if (rows.Count == 0)
        {
            return new RawSheet { Name = name, FirstColumn = 0, Rows = [], MaxShared = -1 };
        }

        if (lastColumn - firstColumn + 1 > maxColumns)
        {
            lastColumn = firstColumn + maxColumns - 1;
            columnsCut = true;
        }

        int width = lastColumn - firstColumn + 1;
        var shaped = new List<(int, RawCell[])>(rows.Count);
        foreach ((int number, var cells) in rows)
        {
            var line = new RawCell[width];
            for (int i = 0; i < width; i++)
            {
                line[i] = cells.TryGetValue(firstColumn + i, out RawCell cell) ? cell : RawCell.Empty;
            }

            shaped.Add((number, line));
        }

        return new RawSheet
        {
            Name = name,
            FirstColumn = firstColumn,
            Rows = shaped,
            RowsTruncated = rowsCut,
            ColumnsTruncated = columnsCut,
            MaxShared = maxShared,
        };
    }

    /// <summary>
    /// Turns one &lt;c&gt; into its text, leaving the reader past that cell so the caller
    /// does not advance it again.
    /// </summary>
    private static RawCell ReadCell(XmlReader reader, string? type, int style,
        XlsxNumberKind[] kinds, string?[] formats, bool date1904)
    {
        string? value = null;
        string inline = string.Empty;

        if (reader.IsEmptyElement)
        {
            reader.Read();
        }
        else
        {
            using var sub = reader.ReadSubtree();
            sub.Read();

            while (!sub.EOF)
            {
                if (sub.NodeType == XmlNodeType.Element)
                {
                    switch (sub.LocalName)
                    {
                        // <f> is the formula; the cached result in <v> beside it is what
                        // Excel last worked out, and the only value there is without a
                        // calculation engine.
                        case "f":
                            sub.Skip();
                            continue;

                        case "is":
                            inline = ReadRichText(sub);
                            continue;

                        case "v":
                            value = sub.ReadElementContentAsString();
                            continue;
                    }
                }

                sub.Read();
            }
        }

        if (inline.Length > 0) return new RawCell(Clean(inline), false, -1);
        if (string.IsNullOrEmpty(value)) return RawCell.Empty;

        switch (type)
        {
            case "s":
                return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int index) &&
                    index >= 0
                    ? new RawCell(string.Empty, false, index)
                    : RawCell.Empty;

            case "b":
                return new RawCell(value == "1" ? "TRUE" : "FALSE", false, -1);

            // An error and a formula's string result are both already text.
            case "e":
            case "str":
                return new RawCell(Clean(value), false, -1);

            case "inlineStr":
                return RawCell.Empty;   // the text was in <is>, handled above

            case "d":
                return DateTime.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime iso)
                    ? new RawCell(iso.ToString(iso.TimeOfDay == TimeSpan.Zero ? "d" : "g",
                        CultureInfo.CurrentCulture), true, -1)
                    : new RawCell(Clean(value), false, -1);
        }

        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number))
        {
            return new RawCell(Clean(value), false, -1);
        }

        XlsxNumberKind kind = style >= 0 && style < kinds.Length ? kinds[style] : XlsxNumberKind.General;
        string? format = style >= 0 && style < formats.Length ? formats[style] : null;
        return new RawCell(FormatNumber(number, kind, format, date1904), true, -1);
    }

    /// <summary>
    /// Prints a number the way the cell's format asks: a date or time as the user's
    /// Windows format, a digit pattern as Excel spelled it, anything else plain.
    /// </summary>
    private static string FormatNumber(double value, XlsxNumberKind kind, string? format, bool date1904)
    {
        var culture = CultureInfo.CurrentCulture;

        if (kind != XlsxNumberKind.General && FromSerial(value, date1904) is { } moment)
        {
            return kind switch
            {
                XlsxNumberKind.Time => moment.ToString("T", culture),
                XlsxNumberKind.Date => moment.ToString("d", culture),
                _ => moment.TimeOfDay == TimeSpan.Zero
                    ? moment.ToString("d", culture)
                    : moment.ToString("g", culture),
            };
        }

        if (format is not null)
        {
            try
            {
                return value.ToString(format, culture);
            }
            catch (FormatException)
            {
                // A pattern that passed the filter but .NET still will not take.
            }
        }

        return value.ToString(culture);
    }

    /// <summary>The date a serial number stands for, or null when it is out of range.</summary>
    /// <remarks>
    /// Excel's day 1 is 1900-01-01 and it believes 1900 was a leap year, so from
    /// 1900-03-01 on every serial is one more than the real count of days -- which is why
    /// the usual base is 1899-12-30 rather than 1899-12-31. Below 60 the bug has not
    /// happened yet and the earlier base is the right one; 60 itself is Excel's 29th of
    /// February, a day that did not exist. A workbook saved by the old Mac Excel counts
    /// from 1904 instead and says so in workbookPr.
    /// </remarks>
    public static DateTime? FromSerial(double serial, bool date1904 = false)
    {
        if (double.IsNaN(serial) || serial < 0) return null;

        DateTime epoch = date1904
            ? new DateTime(1904, 1, 1)
            : serial < 60 ? new DateTime(1899, 12, 31) : new DateTime(1899, 12, 30);

        // Split off the day: a time of day is a binary fraction of one, so 0.5 is noon
        // but 11:30 is 0.4791666666666667, and rounding to the second avoids 11:29:59.
        double days = Math.Floor(serial);
        if (days > 2958465) return null;   // past 9999-12-31
        double seconds = Math.Round((serial - days) * 86400);

        try
        {
            return epoch.AddDays(days).AddSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>
    /// Flattens a value for a one-line cell: a line break inside a cell, and the control
    /// characters a generator may leave behind, would otherwise stretch the row.
    /// </summary>
    private static string Clean(string text)
    {
        bool plain = true;
        foreach (char c in text)
        {
            if (char.IsControl(c)) { plain = false; break; }
        }

        if (plain) return text;

        var clean = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (c == '\r') continue;
            clean.Append(char.IsControl(c) ? ' ' : c);
        }

        return clean.ToString().Trim();
    }
}
