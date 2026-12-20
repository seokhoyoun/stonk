using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Stonk.Backtest.Cli.MfHistory;

/// <summary>Result of parsing one OpenDART <c>현금ㆍ현물배당결정</c> <c>document.xml</c> ZIP archive.</summary>
public sealed record ParsedDividendFiling(
    string DividendKind,
    bool IsCashDividend,
    bool IsInKindOnly,
    decimal? CommonCashDividend,
    decimal? PreferredCashDividend,
    DateOnly? RecordDate,
    DateOnly? PayDate,
    bool Differential,
    bool IsWithdrawn,
    string? Warning);

/// <summary>
/// Parses OpenDART <c>현금ㆍ현물배당결정</c> (<c>pblntf_ty=I</c>, <c>I001</c>) <c>document.xml</c> ZIP archives
/// (docs/holding-period.md 5.6, H6). Handles standard DART XML (<c>&lt;TR&gt;</c>/<c>&lt;TD&gt;</c>/<c>&lt;TE&gt;</c>/<c>&lt;TU&gt;</c>)
/// and HTML tables, skips <c>[기재정정]</c> correction summary tables (<c>정정전</c>/<c>정정후</c>) so the revised main
/// disclosure table is always read, and extracts dividend kind, cash dividend per share (보통주식/종류주식),
/// record date (배당기준일), payment date (배당금지급 예정일자), and differential dividend (차등배당).
/// </summary>
public static partial class DartDividendParser
{
    public const string KindAnnual = "annual";
    public const string KindInterim = "interim";
    public const string KindQuarterly = "quarterly";
    public const string KindSpecial = "special";

    /// <summary>
    /// True when an OpenDART <c>list.json</c> <c>report_nm</c> is a listed company's own cash/in-kind dividend decision
    /// (<c>현금ㆍ현물배당결정</c>, <c>[기재정정]</c> included). Excludes subsidiary disclosures
    /// (<c>자회사의 주요경영사항</c>) and record-date-only notices (<c>주주명부폐쇄(기준일)결정</c>).
    /// </summary>
    public static bool IsCashDividendReport(string? reportName)
    {
        if (string.IsNullOrWhiteSpace(reportName))
        {
            return false;
        }

        var compact = CompactTitle(reportName);
        if (compact.Contains("자회사", StringComparison.Ordinal)
            || compact.Contains("주주명부", StringComparison.Ordinal)
            || compact.Contains("기준일결정", StringComparison.Ordinal))
        {
            return false;
        }

        return compact.Contains("현금현물배당결정", StringComparison.Ordinal)
               || compact.Contains("현금배당결정", StringComparison.Ordinal);
    }

    public static bool IsCorrectionReport(string? reportName) =>
        !string.IsNullOrWhiteSpace(reportName) && reportName.Contains("기재정정", StringComparison.Ordinal);

    /// <summary>Parses a raw <c>document.xml</c> ZIP byte array.</summary>
    public static ParsedDividendFiling? ParseZip(byte[] zipBytes, out string? error) =>
        ParseZip(zipBytes, out error, out _);

    /// <summary>
    /// Parses a raw <c>document.xml</c> ZIP byte array; <paramref name="encoding"/> says how the chosen document was
    /// read (<c>declared → read</c>, e.g. <c>euc-kr → utf-8</c>), so a report can count documents by encoding (stonk#89).
    /// </summary>
    public static ParsedDividendFiling? ParseZip(byte[] zipBytes, out string? error, out string? encoding)
    {
        ArgumentNullException.ThrowIfNull(zipBytes);
        error = null;
        encoding = null;
        if (zipBytes.Length < 4 || zipBytes[0] != (byte)'P' || zipBytes[1] != (byte)'K')
        {
            error = "ZIP 형식이 아닙니다.";
            return null;
        }

        List<(string Name, string Content, string Encoding)> docs = [];
        try
        {
            using var stream = new MemoryStream(zipBytes, writable: false);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            foreach (var entry in archive.Entries)
            {
                if (entry.Length == 0)
                {
                    continue;
                }

                var ext = Path.GetExtension(entry.Name);
                if (!ext.Equals(".xml", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".htm", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".html", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                using var entryStream = entry.Open();
                using var buffer = new MemoryStream();
                entryStream.CopyTo(buffer);
                var text = DecodeText(buffer.ToArray(), out var encError, out var encodingNote);
                if (text is null)
                {
                    error ??= encError;
                    encoding ??= encodingNote;
                    continue;
                }

                docs.Add((entry.FullName, text, encodingNote));
            }
        }
        catch (InvalidDataException ex)
        {
            error = $"ZIP을 풀 수 없습니다: {ex.Message}";
            return null;
        }

        if (docs.Count == 0)
        {
            error ??= "ZIP 안에 XML/HTML 문서가 없습니다.";
            return null;
        }

        // Prefer the entry that actually contains the dividend table (배당기준일 + 배당금).
        var chosen = docs.FirstOrDefault(d =>
            d.Content.Contains("배당기준일", StringComparison.Ordinal)
            && d.Content.Contains("배당금", StringComparison.Ordinal));
        if (chosen.Content is null)
        {
            chosen = docs.OrderByDescending(d => d.Content.Length).First();
        }

        encoding = chosen.Encoding;
        return ParseDocument(chosen.Content, out error);
    }

    /// <summary>Parses the XML/HTML text of one OpenDART <c>현금ㆍ현물배당결정</c> document.</summary>
    public static ParsedDividendFiling? ParseDocument(string documentText, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(documentText))
        {
            error = "문서 본문이 비었습니다.";
            return null;
        }

        var tables = ExtractTables(documentText);
        if (tables.Count == 0)
        {
            error = "문서에서 표(TABLE)를 찾지 못했습니다.";
            return null;
        }

        // In [기재정정] filings, the first table(s) are the correction header (정정전/정정후) and the revised main
        // disclosure table appears afterward. Pick the last non-correction table that contains dividend fields.
        var mainTable = SelectMainDividendTable(tables);
        if (mainTable is null || !HasRecordDateAndAmount(mainTable))
        {
            // No single table holds both the record date and the amount: try every row of the document as one table.
            var whole = SelectWholeDocumentRows(documentText);
            if (whole is not null && (mainTable is null || HasRecordDateAndAmount(whole)))
            {
                mainTable = whole;
            }
        }

        if (mainTable is null)
        {
            error = "배당 결정 항목 표를 찾지 못했습니다.";
            return null;
        }

        string? kindRaw = null;
        string? typeRaw = null;
        decimal? common = null;
        decimal? preferred = null;
        DateOnly? recordDate = null;
        DateOnly? payDate = null;
        var differential = false;
        var notes = new StringBuilder();
        var inPerShareDividendSection = false;
        var inOtherSection = false;

        foreach (var row in mainTable)
        {
            if (row.Count == 0)
            {
                continue;
            }

            var joined = string.Join(" ", row);
            var firstCompact = CompactLabel(row[0]);
            var secondCompact = row.Count > 1 ? CompactLabel(row[1]) : string.Empty;

            // Detect section switches.
            if (firstCompact.Contains("1주당배당금", StringComparison.Ordinal)
                || firstCompact.Contains("주당배당금", StringComparison.Ordinal))
            {
                inPerShareDividendSection = true;
                inOtherSection = false;
                ExtractShareClassAmount(row, ref common, ref preferred);
                continue;
            }

            if (firstCompact.Contains("시가배당", StringComparison.Ordinal)
                || firstCompact.Contains("배당금총액", StringComparison.Ordinal)
                || firstCompact.Contains("배당기준일", StringComparison.Ordinal)
                || firstCompact.Contains("배당금지급", StringComparison.Ordinal)
                || firstCompact.Contains("지급예정", StringComparison.Ordinal)
                || firstCompact.Contains("승인기관", StringComparison.Ordinal)
                || firstCompact.Contains("주주총회", StringComparison.Ordinal)
                || firstCompact.Contains("이사회결의", StringComparison.Ordinal)
                || firstCompact.Contains("사외이사", StringComparison.Ordinal)
                || firstCompact.Contains("차등배당", StringComparison.Ordinal)
                || firstCompact.Contains("기타투자판단", StringComparison.Ordinal))
            {
                inPerShareDividendSection = false;
            }

            if (inPerShareDividendSection)
            {
                if (firstCompact.Contains("보통주식", StringComparison.Ordinal)
                    || firstCompact.Contains("종류주식", StringComparison.Ordinal)
                    || firstCompact.Contains("우선주", StringComparison.Ordinal)
                    || secondCompact.Contains("보통주식", StringComparison.Ordinal)
                    || secondCompact.Contains("종류주식", StringComparison.Ordinal))
                {
                    ExtractShareClassAmount(row, ref common, ref preferred);
                    continue;
                }
            }

            if (firstCompact.Contains("배당구분", StringComparison.Ordinal))
            {
                kindRaw = LastNonEmpty(row, skipFirst: 1);
            }
            else if (firstCompact.Contains("배당종류", StringComparison.Ordinal))
            {
                typeRaw = LastNonEmpty(row, skipFirst: 1);
            }
            else if (firstCompact.Contains("배당기준일", StringComparison.Ordinal))
            {
                recordDate ??= ParseKoreanDate(LastNonEmpty(row, skipFirst: 1));
            }
            else if (firstCompact.Contains("배당금지급예정", StringComparison.Ordinal)
                     || firstCompact.Contains("지급예정일자", StringComparison.Ordinal)
                     || firstCompact.Contains("지급예정일", StringComparison.Ordinal))
            {
                payDate ??= ParseKoreanDate(LastNonEmpty(row, skipFirst: 1));
            }
            else if (firstCompact.Contains("차등배당여부", StringComparison.Ordinal)
                     || (firstCompact.Contains("차등배당", StringComparison.Ordinal) && !inOtherSection))
            {
                var answer = LastNonEmpty(row, skipFirst: 1);
                if (answer is not null && answer.Contains("해당", StringComparison.Ordinal)
                    && !answer.Contains("미해당", StringComparison.Ordinal)
                    && !answer.Contains("해당없음", StringComparison.Ordinal)
                    && !answer.Contains("해당사항없음", StringComparison.Ordinal))
                {
                    differential = true;
                }
            }
            else if (firstCompact.Contains("기타투자판단", StringComparison.Ordinal))
            {
                inOtherSection = true;
                for (var i = 1; i < row.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(row[i]))
                    {
                        notes.AppendLine(row[i]);
                    }
                }
            }
            else if (inOtherSection)
            {
                notes.AppendLine(joined);
            }
        }

        // Also check any nested/subsequent notes text for differential dividend general-shareholder amounts.
        var notesText = notes.ToString();
        var isCash = typeRaw is null
            || typeRaw.Contains("현금", StringComparison.Ordinal)
            || (!typeRaw.Contains("현물", StringComparison.Ordinal) && !typeRaw.Contains("주식", StringComparison.Ordinal));
        var isInKindOnly = typeRaw is not null
            && !typeRaw.Contains("현금", StringComparison.Ordinal)
            && (typeRaw.Contains("현물", StringComparison.Ordinal) || typeRaw.Contains("주식", StringComparison.Ordinal));

        string? warning = null;
        if (differential && (common is null or <= 0m) && notesText.Length > 0)
        {
            common = TryExtractGeneralShareholderDividend(notesText);
            if (common is > 0m)
            {
                warning = "differential-from-notes";
            }
        }

        var isWithdrawn = (documentText.Contains("배당결정 철회", StringComparison.Ordinal)
                           || documentText.Contains("배당 철회", StringComparison.Ordinal)
                           || documentText.Contains("배당취소", StringComparison.Ordinal))
                          && (common is null or 0m) && (preferred is null or 0m);

        if (recordDate is null && !isWithdrawn && !isInKindOnly)
        {
            error = "배당기준일을 찾지 못했습니다.";
            return null;
        }

        return new ParsedDividendFiling(
            NormalizeDividendKind(kindRaw),
            isCash,
            isInKindOnly,
            common,
            preferred,
            recordDate,
            payDate,
            differential,
            isWithdrawn,
            warning);
    }

    private static List<List<string>>? SelectMainDividendTable(List<List<List<string>>> tables)
    {
        List<List<string>>? best = null;
        var bestScore = 0;

        foreach (var table in tables)
        {
            // Skip [기재정정] correction summary tables (they list 정정전/정정후 side-by-side).
            if (IsCorrectionSummaryTable(table))
            {
                continue;
            }

            var score = ScoreDividendTable(table);

            // Use >= so if the same table appears after a correction preamble, the later (revised) table wins.
            if (score >= 4 && score >= bestScore)
            {
                bestScore = score;
                best = table;
            }
        }

        return best;
    }

    /// <summary>
    /// How much a table looks like the dividend decision table. Labels are compared without spaces and punctuation,
    /// so "배당 기준일", "1 주당 배당금" or a label broken by a line tag still count.
    /// </summary>
    private static int ScoreDividendTable(List<List<string>> table)
    {
        var flat = CompactLabel(string.Concat(table.SelectMany(r => r)));
        var score = 0;
        if (flat.Contains("배당기준일", StringComparison.Ordinal))
        {
            score += 4;
        }

        if (flat.Contains("주당배당금", StringComparison.Ordinal))
        {
            score += 4;
        }

        if (flat.Contains("배당구분", StringComparison.Ordinal))
        {
            score += 2;
        }

        if (flat.Contains("배당종류", StringComparison.Ordinal))
        {
            score += 2;
        }

        if (flat.Contains("지급", StringComparison.Ordinal))
        {
            score += 1;
        }

        return score;
    }

    private static bool HasRecordDateAndAmount(List<List<string>> table)
    {
        var flat = CompactLabel(string.Concat(table.SelectMany(r => r)));
        return flat.Contains("배당기준일", StringComparison.Ordinal) && flat.Contains("주당배당금", StringComparison.Ordinal);
    }

    /// <summary>
    /// When no single table holds the dividend fields (a layout that nests the items in tables inside a table), every
    /// row of the document, [기재정정] summary tables left out, read as one table.
    /// </summary>
    private static List<List<string>>? SelectWholeDocumentRows(string documentText)
    {
        var withoutCorrections = TableRegex().Replace(documentText, m =>
        {
            var rows = ExtractRows(m.Value);
            return rows.Count > 0 && IsCorrectionSummaryTable(rows) ? string.Empty : m.Value;
        });
        var all = ExtractRows(withoutCorrections);
        return all.Count > 0 && ScoreDividendTable(all) >= 4 ? all : null;
    }

    private static bool IsCorrectionSummaryTable(List<List<string>> table)
    {
        foreach (var row in table.Take(5))
        {
            var hasBefore = row.Any(c => CompactLabel(c).Contains("정정전", StringComparison.Ordinal));
            var hasAfter = row.Any(c => CompactLabel(c).Contains("정정후", StringComparison.Ordinal));
            if (hasBefore && hasAfter)
            {
                return true;
            }
        }

        return false;
    }

    private static List<List<List<string>>> ExtractTables(string text)
    {
        var tables = new List<List<List<string>>>();
        // Match innermost/non-nested tables first; if a document wraps everything in an outer layout table,
        // inner <TABLE> elements match cleanly, and if none match, fall back to scanning all <TR> rows.
        var tableMatches = TableRegex().Matches(text);
        if (tableMatches.Count > 0)
        {
            foreach (Match tableMatch in tableMatches)
            {
                var rows = ExtractRows(tableMatch.Value);
                if (rows.Count > 0)
                {
                    tables.Add(rows);
                }
            }
        }

        if (tables.Count == 0)
        {
            var rows = ExtractRows(text);
            if (rows.Count > 0)
            {
                tables.Add(rows);
            }
        }

        return tables;
    }

    private static List<List<string>> ExtractRows(string html)
    {
        var rows = new List<List<string>>();
        foreach (Match tr in RowRegex().Matches(html))
        {
            var cells = new List<string>();
            foreach (Match cell in CellRegex().Matches(tr.Groups[1].Value))
            {
                var cleaned = CleanCell(cell.Groups[1].Value);
                cells.Add(cleaned);
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
            }
        }

        return rows;
    }

    private static void ExtractShareClassAmount(List<string> row, ref decimal? common, ref decimal? preferred)
    {
        for (var i = 0; i < row.Count; i++)
        {
            var label = CompactLabel(row[i]);
            if (label.Contains("보통주식", StringComparison.Ordinal) || label.Contains("보통주", StringComparison.Ordinal))
            {
                var value = FindAmountAfter(row, i);
                if (value is not null)
                {
                    common = value;
                }
            }
            else if (label.Contains("종류주식", StringComparison.Ordinal) || label.Contains("우선주", StringComparison.Ordinal))
            {
                var value = FindAmountAfter(row, i);
                if (value is not null)
                {
                    preferred = value;
                }
            }
        }
    }

    private static decimal? FindAmountAfter(List<string> row, int labelIndex)
    {
        // First check if the amount is inline in the same cell (e.g. "보통주식 : 1,530").
        var colon = row[labelIndex].IndexOf(':');
        if (colon >= 0 && ParseAmount(row[labelIndex][(colon + 1)..]) is { } inline)
        {
            return inline;
        }

        for (var j = labelIndex + 1; j < row.Count; j++)
        {
            var text = row[j].Trim();
            if (text.Length == 0)
            {
                continue;
            }

            return ParseAmount(text);
        }

        return null;
    }

    /// <summary>
    /// Attempts to extract the general/minority shareholder (일반주주/소액주주) cash dividend per share from free-text
    /// notes when a differential dividend (차등배당) leaves the main common-stock cell blank or '-'.
    /// </summary>
    public static decimal? TryExtractGeneralShareholderDividend(string notes)
    {
        var match = GeneralShareholderDividendRegex().Match(notes);
        if (!match.Success)
        {
            return null;
        }

        return ParseAmount(match.Groups[1].Value);
    }

    public static decimal? ParseAmount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed is "-" or "—" or "–" or "없음" or "미정" or "해당없음")
        {
            return null;
        }

        // Remove won suffix and commas.
        trimmed = trimmed.Replace("원", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Trim();
        if (decimal.TryParse(trimmed, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && value >= 0m)
        {
            return value;
        }

        return null;
    }

    public static DateOnly? ParseKoreanDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var trimmed = text.Trim();
        if (trimmed is "-" or "—" or "–" or "미정" or "없음")
        {
            return null;
        }

        var match = IsoOrDotDateRegex().Match(trimmed);
        if (match.Success
            && int.TryParse(match.Groups[1].Value, CultureInfo.InvariantCulture, out var y)
            && int.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var m)
            && int.TryParse(match.Groups[3].Value, CultureInfo.InvariantCulture, out var d)
            && TryDate(y, m, d, out var date))
        {
            return date;
        }

        var kor = KoreanDateRegex().Match(trimmed);
        if (kor.Success
            && int.TryParse(kor.Groups[1].Value, CultureInfo.InvariantCulture, out y)
            && int.TryParse(kor.Groups[2].Value, CultureInfo.InvariantCulture, out m)
            && int.TryParse(kor.Groups[3].Value, CultureInfo.InvariantCulture, out d)
            && TryDate(y, m, d, out date))
        {
            return date;
        }

        var compact = CompactDateRegex().Match(trimmed);
        if (compact.Success
            && DateOnly.TryParseExact(compact.Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
        {
            return date;
        }

        return null;
    }

    private static bool TryDate(int year, int month, int day, out DateOnly date)
    {
        if (year is >= 1990 and <= 2100 && month is >= 1 and <= 12 && day >= 1 && day <= DateTime.DaysInMonth(year, month))
        {
            date = new DateOnly(year, month, day);
            return true;
        }

        date = default;
        return false;
    }

    private static string NormalizeDividendKind(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return KindAnnual;
        }

        if (raw.Contains("결산", StringComparison.Ordinal))
        {
            return KindAnnual;
        }

        if (raw.Contains("분기", StringComparison.Ordinal))
        {
            return KindQuarterly;
        }

        if (raw.Contains("중간", StringComparison.Ordinal))
        {
            return KindInterim;
        }

        return KindSpecial;
    }

    private static string? LastNonEmpty(List<string> row, int skipFirst)
    {
        for (var i = row.Count - 1; i >= skipFirst; i--)
        {
            if (!string.IsNullOrWhiteSpace(row[i]))
            {
                return row[i];
            }
        }

        return null;
    }

    /// <summary>
    /// Reads a document's bytes. Bytes that are valid UTF-8 and not plain ASCII are UTF-8 whatever the document
    /// declares: a cp949 Korean text is practically never valid UTF-8, and DART's newer documents declare euc-kr
    /// while being UTF-8, which read as cp949 lose every Korean label (stonk#89). Otherwise the declared encoding
    /// (Korean names as cp949), and cp949 under a utf-8 declaration (stonk#121). <paramref name="encoding"/> is
    /// <c>declared → read</c>.
    /// </summary>
    internal static string? DecodeText(byte[] bytes, out string? error, out string encoding)
    {
        error = null;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            encoding = "bom → utf-8";
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            encoding = "bom → utf-16le";
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            encoding = "bom → utf-16be";
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        }

        // The XML/HTML encoding declaration in the ASCII head.
        var headLen = Math.Min(bytes.Length, 512);
        var head = Encoding.ASCII.GetString(bytes, 0, headLen);
        var encMatch = EncodingDeclRegex().Match(head);
        var declared = encMatch.Success ? encMatch.Groups[1].Value.Trim().ToLowerInvariant() : "(없음)";

        var utf8 = TryStrictUtf8(bytes, out var hasNonAscii);
        if (utf8 is not null && hasNonAscii)
        {
            encoding = $"{declared} → utf-8";
            return utf8;
        }

        if (encMatch.Success && declared is not ("utf-8" or "utf8"))
        {
            var named = EncodingNamed(declared);
            if (named is null)
            {
                encoding = $"{declared} → ?";
                error = $"지원하지 않는 인코딩 '{encMatch.Groups[1].Value.Trim()}' 입니다.";
                return null;
            }

            encoding = $"{declared} → {(ReferenceEquals(named, DartOldParser.Cp949) ? "cp949" : named.WebName)}";
            return named.GetString(bytes);
        }

        // No declaration or a utf-8 one: plain ASCII as it is, cp949 when the bytes are not UTF-8 (stonk#121).
        if (utf8 is not null)
        {
            encoding = $"{declared} → utf-8";
            return utf8;
        }

        encoding = $"{declared} → cp949";
        return DartOldParser.Cp949.GetString(bytes);
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string? TryStrictUtf8(byte[] bytes, out bool hasNonAscii)
    {
        hasNonAscii = bytes.Any(b => b >= 0x80);
        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    /// <summary>
    /// The encoding a document declares. The Korean names are read as cp949 — the superset of EUC-KR that DART's
    /// documents are written in — and every non-Unicode name is looked up in the code-page provider, which .NET
    /// (Core/5+) does not consult by itself, so <c>Encoding.GetEncoding("euc-kr")</c> alone fails (stonk#89).
    /// </summary>
    internal static Encoding? EncodingNamed(string name)
    {
        var key = name.Trim().ToLowerInvariant();
        if (key is "euc-kr" or "euckr" or "cp949" or "ms949" or "x-windows-949" or "windows-949" or "ks_c_5601-1987" or "ks_c_5601" or "ksc5601" or "korean")
        {
            return DartOldParser.Cp949;
        }

        try
        {
            return CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static string CleanCell(string raw)
    {
        var noTags = TagRegex().Replace(raw, " ");
        var decoded = WebUtility.HtmlDecode(noTags);
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }

    private static string CompactTitle(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch is 'ㆍ' or '·' or '‧' or '.' or ',' or '/' or '-')
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string CompactLabel(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch is '-' or 'ㆍ' or '·' or '.' or ':' or '(' or ')')
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    // Matches a TABLE block that does not contain another nested <TABLE ...> inside it.
    [GeneratedRegex(@"<table\b[^>]*>(?:(?!</?table\b).)*?</table>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TableRegex();

    [GeneratedRegex(@"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex RowRegex();

    [GeneratedRegex(@"<(?:td|th|te|tu)\b[^>]*>(.*?)</(?:td|th|te|tu)>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex CellRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex TagRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"(\d{4})\s*[-./]\s*(\d{1,2})\s*[-./]\s*(\d{1,2})", RegexOptions.CultureInvariant)]
    private static partial Regex IsoOrDotDateRegex();

    [GeneratedRegex(@"(\d{4})\s*년\s*(\d{1,2})\s*월\s*(\d{1,2})\s*일", RegexOptions.CultureInvariant)]
    private static partial Regex KoreanDateRegex();

    [GeneratedRegex(@"\b(20\d{2}[01]\d[0-3]\d)\b", RegexOptions.CultureInvariant)]
    private static partial Regex CompactDateRegex();

    [GeneratedRegex(@"(?:encoding|charset)\s*=\s*[""']?([A-Za-z0-9._-]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EncodingDeclRegex();

    [GeneratedRegex(@"(?:일반주주|소액주주|일반\s*보통주)[^\d\r\n]{0,20}([\d,]+(?:\.\d+)?)\s*원?", RegexOptions.CultureInvariant)]
    private static partial Regex GeneralShareholderDividendRegex();
}
