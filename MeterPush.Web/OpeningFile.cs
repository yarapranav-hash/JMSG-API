using System.Globalization;

// Reads the opening-readings file (.xlsx or .csv) of the monthly push: one row per meter, first row = column names (not case sensitive).
// Two layouts work:
//  - the template: Service No, UKSCNO (cross-check, optional), Opening Reading, Opening Date (optional: becomes op_rdgdt) - meters are matched on the service number;
//  - a billing file with METER NO, CLOSING READING (= the opening reading of this month's push), Service No (cross-check, optional) and
//    Present month reading date (optional: becomes op_rdgdt) - meters are matched on the meter number.
// The other columns are ignored.
static class OpeningFile
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    static readonly string[] MeterNames = { "meter no", "meter no.", "meter number", "meter_no", "meterno", "meter" };
    // "closing reading" comes first on purpose: a billing file has BOTH an "opening reading" (last month's opening) and a "closing reading" (last month's
    // closing = the opening of this push), and the closing one is the one to use. The template only has "Opening Reading".
    static readonly string[] ReadingNames = { "closing reading", "closing_reading", "closing kwh", "closing", "opening reading", "opening_reading", "opening kwh", "opening" };
    static readonly string[] DateNames = { "opening date", "opening_date", "opening reading date", "present month reading date", "reading date", "present month reading dt" };
    static readonly string[] ServiceNames = { "service no", "service no.", "service number", "service_no", "serviceno", "service", "scno" };
    static readonly string[] UniqueNames = { "ukscno", "unique no", "unique service no", "unique_scno", "uniqueserviceno" };
    static readonly string[] DateFormats = { "dd.MM.yyyy", "d.M.yyyy", "dd/MM/yyyy", "d/M/yyyy", "dd-MM-yyyy", "d-M-yyyy", "yyyy-MM-dd" };

    // the columns of the template and what to put in them (the second sheet of the template file)
    public static readonly string[] TemplateColumns = { "Service No", "UKSCNO", "Opening Reading", "Opening Date" };
    public static readonly string[][] TemplateHelp =
    {
        new[] { "Column", "What to fill", "Example" },
        new[] { "Service No", "The service number of the meter, as in the meter list.", "0216 00011" },
        new[] { "UKSCNO", "The 9-digit unique service number. Optional: when filled it is checked against the unique number of that service, a row that differs is ignored.", "101462183" },
        new[] { "Opening Reading", "The kWh reading that is the opening of this push: last month closing reading. A number, no text.", "5992.24" },
        new[] { "Opening Date", "The date of that reading (becomes op_rdgdt). Optional, as dd/MM/yyyy or a normal Excel date. Left blank: the normal opening date (30 Sep for a November push) is used.", "30/09/2026" },
        new[] { "", "", "" },
        new[] { "Notes", "Only the first sheet is read. One row per meter; only the meters you list use this file, all other meters take their opening reading from the meter data as usual.", "" },
        new[] { "", "A row with no Opening Reading, with a reading that is not a number, or whose Service No appears twice is ignored (that meter uses the normal opening reading).", "" },
    };

    public sealed record Result(Dictionary<string, OpeningRow> Rows, List<string> Notes, int Total);

    static string? Find(Dictionary<string, string> first, string[] names) => names.FirstOrDefault(first.ContainsKey);
    static string NormSvc(string s) => s.Replace(" ", "").Trim().ToUpperInvariant();

    public static Result Read(string fileName, Stream input)
    {
        var rows = UploadFile.Read(fileName, input);
        var first = rows[0];
        var meterCol = Find(first, MeterNames);
        var serviceCol = Find(first, ServiceNames);
        if (meterCol == null && serviceCol == null) throw new InvalidOperationException("The file needs a 'Service No' column (or a 'METER NO' column) in the first row.");
        var readingCol = Find(first, ReadingNames) ?? throw new InvalidOperationException("The file has no 'Opening Reading' (or 'CLOSING READING') column in the first row.");
        var dateCol = Find(first, DateNames);
        var uniqueCol = Find(first, UniqueNames);

        var notes = new List<string>();
        var parsed = new List<(string Key, string RowNo, OpeningRow Row)>();
        int blank = 0, bad = 0, noKey = 0, undated = 0;
        var badRows = new List<string>();

        foreach (var r in rows)
        {
            var svc = serviceCol == null ? "" : r.GetValueOrDefault(serviceCol, "").Trim();
            // meter number column present: matched on the meter number; otherwise on the service number
            var key = meterCol != null ? r.GetValueOrDefault(meterCol, "").Trim().ToUpperInvariant() : (svc == "" ? "" : "S:" + NormSvc(svc));
            if (key == "") { noKey++; continue; }
            var reading = r.GetValueOrDefault(readingCol, "").Trim();
            if (reading == "") { blank++; continue; }
            if (!decimal.TryParse(reading, NumberStyles.Number, Inv, out var kwh) || kwh < 0)
            {
                bad++;
                if (badRows.Count < 5) badRows.Add(r.GetValueOrDefault("_row", "?"));
                continue;
            }
            DateTime? date = dateCol == null ? null : ParseDate(r.GetValueOrDefault(dateCol, ""));
            if (date == null) undated++;
            var uk = uniqueCol == null ? "" : r.GetValueOrDefault(uniqueCol, "").Trim();
            parsed.Add((key, r.GetValueOrDefault("_row", "?"), new OpeningRow(kwh, date, svc == "" ? null : svc, uk == "" ? null : uk)));
        }

        // a key that appears twice can't be matched safely: both rows are left out
        var dupKeys = parsed.GroupBy(p => p.Key).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        var dupSet = new HashSet<string>(dupKeys);
        var result = new Dictionary<string, OpeningRow>(StringComparer.Ordinal);
        foreach (var p in parsed.Where(p => !dupSet.Contains(p.Key))) result[p.Key] = p.Row;

        var what = meterCol != null ? "meter number" : "service number";
        notes.Add($"{rows.Count:N0} row(s) read, {result.Count:N0} usable (meters are matched on the {what}).");
        if (blank > 0) notes.Add($"{blank:N0} row(s) have no opening reading - those meters use the normal opening reading.");
        if (bad > 0) notes.Add($"{bad:N0} row(s) have an opening reading that is not a number (rows {string.Join(", ", badRows)}{(bad > badRows.Count ? ", ..." : "")}) - ignored.");
        if (noKey > 0) notes.Add($"{noKey:N0} row(s) have no {what} - ignored.");
        if (dupKeys.Count > 0) notes.Add($"{dupKeys.Count:N0} {what}(s) appear more than once ({string.Join(", ", dupKeys.Take(5).Select(k => k.StartsWith("S:") ? k[2..] : k))}{(dupKeys.Count > 5 ? ", ..." : "")}) - left out, those meters use the normal opening reading.");
        if (dateCol == null) notes.Add("No opening date column - op_rdgdt stays the normal opening date.");
        else if (undated > 0) notes.Add($"{undated:N0} usable row(s) have no readable opening date (dd/MM/yyyy) - op_rdgdt stays the normal opening date for them.");
        if (meterCol != null && serviceCol == null) notes.Add("No 'Service No' column - meters are matched on the meter number only.");
        return new Result(result, notes, rows.Count);
    }

    static DateTime? ParseDate(string s)
    {
        s = s.Trim();
        if (s == "") return null;
        if (DateTime.TryParseExact(s, DateFormats, Inv, DateTimeStyles.None, out var d)) return d.Date;
        // a real Excel date arrives as a serial number
        if (double.TryParse(s, NumberStyles.Float, Inv, out var serial) && serial > 20000 && serial < 80000) return DateTime.FromOADate(Math.Floor(serial)).Date;
        return null;
    }
}
