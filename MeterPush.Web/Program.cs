using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;

// MeterPush.Web - browser front end for the monthly push (setMonthly).
//   Run screen    : preview what would be sent, then send exactly that
//   History screen: what was sent / skipped / failed per push date (dbo.PushLog_Monthly + dbo.PushData_Monthly)
// The push logic itself is the same code as the console app (MonthlyPush.cs).

var builder = WebApplication.CreateBuilder(args);
var connStr = builder.Configuration["ConnectionString"] ?? throw new InvalidOperationException("ConnectionString is missing in appsettings.json");
var accessCode = builder.Configuration["AccessCode"] ?? "";
builder.Services.AddHostedService(_ => new HourlyScheduler(connStr)); // automatic hourly push (switched on in the Hourly: Automatic tab)
builder.Services.AddResponseCompression();   // gzip / brotli: the page (65 KB) and the JSON replies travel much smaller over a slow link
var app = builder.Build();
// the full list of meters (Excel/CSV with a 'service' column): the Monthly tab shows which of them were not sent
var allMetersFile = builder.Configuration["AllMetersFile"] is { Length: > 0 } cfgList
    ? cfgList : Path.GetFullPath(Path.Combine(app.Environment.ContentRootPath, "..", "All meter numbers.xlsx"));
Runner.AllMetersFile = allMetersFile;

app.UseResponseCompression();
app.UseDefaultFiles();
// the page is revalidated on every open (a 304 answer is tiny) so a rebuilt page is never served stale
app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = ctx => ctx.Context.Response.Headers["Cache-Control"] = "no-cache" });

// every /api call needs the access code (X-Access-Code header)
app.Use(async (ctx, next) =>
{
    if (accessCode != "" && ctx.Request.Path.StartsWithSegments("/api"))
    {
        var given = ctx.Request.Headers["X-Access-Code"].ToString();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(accessCode)))
        {
            ctx.Response.StatusCode = 401;
            await ctx.Response.WriteAsJsonAsync(new { error = "Wrong or missing access code." });
            return;
        }
    }
    await next();
});

var api = app.MapGroup("/api");

// ------------------------------------------------------------ run screen

api.MapPost("/preview", (PreviewReq req) =>
{
    if (!DateTime.TryParseExact(req.Date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var date))
        return Results.BadRequest(new { error = "Push date must be yyyy-MM-dd." });
    Runner.StoredOpening? opening = null;
    if (!string.IsNullOrEmpty(req.OpeningId) && !Runner.Openings.TryGetValue(req.OpeningId, out opening))
        return Results.BadRequest(new { error = "The opening-readings file is no longer loaded - choose it again (or clear it)." });
    var allowed = AllowedServices(out var listError);
    if (allowed == null) return Results.BadRequest(new { error = listError });
    var job = Runner.StartPreview(connStr, date, req.Limit is > 0 ? req.Limit : null, req.IgnoreLog, req.Auto, opening, allowed, out var error);
    return job == null ? Results.Conflict(new { error }) : Results.Ok(new { jobId = job.Id });
});

// the template for the opening-readings file: sheet 1 = the four column names only (the sheet that is read), sheet 2 = what to fill
api.MapGet("/opening/template", () =>
{
    var book = XlsxWriter.Build(new[]
    {
        ("Opening readings", new List<string[]> { OpeningFile.TemplateColumns }),
        ("How to fill", OpeningFile.TemplateHelp.ToList())
    });
    return Results.File(book, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", "opening_readings_template.xlsx");
});

// ---- opening readings from a file (.xlsx / .csv): kept in memory, then picked in Preview with its id
api.MapPost("/opening/upload", async (HttpRequest req) =>
{
    if (!req.HasFormContentType) return Results.BadRequest(new { error = "Choose a file to upload." });
    var form = await req.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file == null || file.Length == 0) return Results.BadRequest(new { error = "Choose a file to upload." });
    try
    {
        using var stream = file.OpenReadStream();
        var res = OpeningFile.Read(file.FileName, stream);
        if (res.Rows.Count == 0) return Results.BadRequest(new { error = "No usable opening readings in this file. " + string.Join(" ", res.Notes) });
        foreach (var old in Runner.Openings.Where(o => o.Value.Created < DateTime.Now.AddHours(-6)).Select(o => o.Key).ToList()) Runner.Openings.TryRemove(old, out _);
        var id = Guid.NewGuid().ToString("N")[..10];
        Runner.Openings[id] = new Runner.StoredOpening(file.FileName, res.Rows, DateTime.Now);
        return Results.Ok(new { id, name = file.FileName, rows = res.Total, usable = res.Rows.Count, notes = res.Notes });
    }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (System.Xml.XmlException) { return Results.BadRequest(new { error = "This does not look like a valid .xlsx file." }); }
});

// ---- send from an uploaded file (.xlsx / .csv): becomes a plan, then Check the preview -> Send as usual
api.MapGet("/upload/info", () =>
{
    var i = Runner.UploadInfo(connStr);
    return Results.Ok(new { required = i.Required, optional = i.Optional.Select(o => new { name = o.Name, standard = o.Default }) });
});

api.MapGet("/upload/template", () =>
{
    var i = Runner.UploadInfo(connStr);
    var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(string.Join(",", i.All) + "\r\n")).ToArray();
    return Results.File(bytes, "text/csv", "setMonthly_upload_template.csv");
});

api.MapPost("/upload", async (HttpRequest req) =>
{
    if (!req.HasFormContentType) return Results.BadRequest(new { error = "Choose a file to upload." });
    var form = await req.ReadFormAsync();
    var file = form.Files.FirstOrDefault();
    if (file == null || file.Length == 0) return Results.BadRequest(new { error = "Choose a file to upload." });
    if (!DateTime.TryParseExact(form["date"].ToString(), "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var date))
        return Results.BadRequest(new { error = "Push date must be yyyy-MM-dd." });
    var allowed = AllowedServices(out var listError);
    if (allowed == null) return Results.BadRequest(new { error = listError });
    try
    {
        using var stream = file.OpenReadStream();
        var rows = UploadFile.Read(file.FileName, stream);
        var notes = new List<string>();
        var sp = Runner.PlanUpload(connStr, date, form["ignoreLog"].ToString() == "true", rows, file.FileName, notes, allowed);
        return Results.Ok(new { planId = sp.Id, notes });
    }
    catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    catch (System.Xml.XmlException) { return Results.BadRequest(new { error = "This does not look like a valid .xlsx file." }); }
});

api.MapGet("/jobs/active", () => Runner.Active is { } j ? Results.Ok(new { jobId = j.Id, kind = j.Kind, op = j.Op, scheduled = j.Scheduled }) : Results.Ok(new { jobId = (string?)null }));

api.MapGet("/jobs/{id}", (string id, int? from, int? lines) =>
{
    if (!Runner.Jobs.TryGetValue(id, out var j)) return Results.NotFound(new { error = "Unknown job." });
    // the page shows only counts and failures; ?lines=0 returns no log lines (the log is still in the console window)
    string[] lines_;
    var start = Math.Max(0, from ?? 0);
    if (lines == 0) lines_ = Array.Empty<string>();
    else lock (j.Lines) lines_ = j.Lines.Skip(start).ToArray();
    return Results.Ok(new
    {
        id = j.Id, op = j.Op, kind = j.Kind, state = j.State, pushDate = j.PushDate, started = j.Started, finished = j.Finished,
        planId = j.PlanId, error = j.Error, total = j.Total, index = j.Index, pushed = j.Pushed, failed = j.Failed,
        replies = j.Replies.OrderByDescending(r => r.Value).Select(r => new { reply = r.Key, count = r.Value, meaning = ReplyMeaning(r.Key) }),
        failures = FailuresOf(j).Select(f => new { serviceNo = f.ServiceNo, ukscno = f.Unique, reply = f.Reply, meaning = ReplyMeaning(f.Reply), reason = f.Reason, emptyFields = f.Empty }),
        stoppedBecause = j.StoppedBecause, lines = lines_, nextLine = start + lines_.Length
    });
});

// monthly: the meters the API did not accept in this send, with the reply and the values of the request
api.MapGet("/jobs/{id}/failures/download", (string id) =>
{
    if (!Runner.Jobs.TryGetValue(id, out var j)) return Results.NotFound(new { error = "Unknown job." });
    var fails = FailuresOf(j);
    Runner.Plans.TryGetValue(j.PlanId ?? "", out var sp);
    var prms = sp?.Plan.Prms ?? new List<MonthlyPush.Param>();
    var rows = new List<string[]> { new[] { "service_no", "ukscno", "api_reply", "meaning", "fields_left_out" }.Concat(prms.Select(p => p.Name)).ToArray() };
    foreach (var f in fails)
    {
        var it = sp?.Plan.Items.FirstOrDefault(i => i.ServiceNo == f.ServiceNo);
        rows.Add(new[] { f.ServiceNo, f.Unique, f.Reply, ReplyMeaning(f.Reply), string.Join(", ", f.Empty) }
            .Concat(prms.Select(p => it == null ? "" : SentValue(p, it))).ToArray());
    }
    var book = XlsxWriter.Build(new[] { ("Failed", rows) });
    return Results.File(book, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"monthly_failed_{j.PushDate}.xlsx");
});

api.MapPost("/jobs/{id}/stop", (string id) =>
{
    if (!Runner.Jobs.TryGetValue(id, out var j)) return Results.NotFound(new { error = "Unknown job." });
    if (j.State != "Running") return Results.Ok(new { stopped = false });
    j.Cts.Cancel();
    j.Log("Stop requested - finishing the record being sent...");
    return Results.Ok(new { stopped = true });
});

api.MapGet("/plans/{id}", (string id) =>
{
    if (!Runner.Plans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var p = sp.Plan;
    // Meters accepted this month that this preview cannot rebuild (sent from a file, or no reading on the closing days now): without them the
    // "already sent" card would be lower than the unique-sent box. Only for a full preview of the meter data.
    int sentOutside = 0, viaPreview = 0, viaFile = 0, sentTotal = 0;
    if (!p.Quick && p.FileName == null && sp.Opts.Limit <= 0)
        try
        {
            using var db = new SqlConnection(connStr); db.Open();
            (viaPreview, viaFile, sentTotal) = MonthSources(db, new DateTime(p.PushDate.Year, p.PushDate.Month, 1));
            var inPlan = p.Items.Select(i => MeterList.Norm(i.ServiceNo)).Concat(p.Skips.Select(s => MeterList.Norm(s.ServiceNo))).ToHashSet();
            sentOutside = MonthBest(db, new DateTime(p.PushDate.Year, p.PushDate.Month, 1)).Count(kv => kv.Value.Status == "OK" && !inPlan.Contains(kv.Key));
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException) { }
    return Results.Ok(new
    {
        planId = sp.Id, pushDate = p.PushDate.ToString("yyyy-MM-dd"), endpoint = p.Endpoint, created = sp.Created, sent = sp.Sent,
        toSend = p.ToSend.Count, alreadySent = p.Items.Count(i => i.Done) + sentOutside, sentOutside, viaPreview, viaFile, sentTotal, skipped = p.FileName != null ? p.Skips.Count : p.NewSkips,
        limit = sp.Opts.Limit, ignoreLog = sp.Opts.IgnoreLog, quick = p.Quick, examined = p.Examined, fileName = p.FileName,
        openingFile = p.OpeningFileName, openingFromFile = p.OpeningFromFile, openingMismatch = p.OpeningMismatch,
        skippedBreakdown = p.Skips.Where(s => p.FileName != null || !s.Done).GroupBy(s => SkipLabel(s.Why))
            .OrderByDescending(g => g.Count()).Select(g => new { reason = g.Key, count = g.Count() })
    });
});

api.MapGet("/plans/{id}/records", (string id, int? skip, int? take, string? q, string? which) =>
{
    if (!Runner.Plans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    // which=done: the meters already sent in this push date's month (not part of this send)
    var source = which == "done" ? sp.Plan.Items.Where(i => i.Done && !sp.Plan.ToSend.Contains(i)) : sp.Plan.ToSend;
    var rows = source.Where(i => Matches(q, i.ServiceNo, i.Unique, V(i, "meter_no"), V(i, "scno"))).ToList();
    return Results.Ok(new
    {
        total = rows.Count,
        rows = rows.Skip(skip ?? 0).Take(Math.Clamp(take ?? 50, 1, 500)).Select(i => new
        {
            serviceNo = i.ServiceNo, ukscno = V(i, "ukscno"), meterNo = V(i, "meter_no"), scno = V(i, "scno"), dateTime = V(i, "date_time"),
            rmdKva = V(i, "rmd_kva"), rmdKwh = V(i, "rmd_kwh"), closingKwh = V(i, "closing_kwh"), closingKvah = V(i, "closing_kvah"),
            consumedUnits = V(i, "consumed_units"), status = V(i, "status"), alreadySent = i.Done
        })
    });
});

api.MapGet("/plans/{id}/records/{serviceNo}", (string id, string serviceNo) =>
{
    if (!Runner.Plans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var it = sp.Plan.Items.FirstOrDefault(i => i.ServiceNo == serviceNo);
    if (it == null) return Results.NotFound(new { error = "Not in this preview." });
    return Results.Ok(new
    {
        serviceNo = it.ServiceNo, openingKwh = it.Info.OpeningKwh, openingReadDate = it.Info.OpeningReadDate, mdReadDate = it.Info.MdReadDate,
        values = sp.Plan.Prms.Select(p => new { name = p.Name, sent = SentValue(p, it) }),
        xml = MonthlyPush.MaskPassword(it.Xml)
    });
});

api.MapGet("/plans/{id}/skipped", (string id, int? skip, int? take, string? q) =>
{
    if (!Runner.Plans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var rows = sp.Plan.Skips.Where(s => (sp.Plan.FileName != null || !s.Done) && Matches(q, s.ServiceNo, s.Unique, s.Why)).ToList();
    return Results.Ok(new
    {
        total = rows.Count,
        rows = rows.Skip(skip ?? 0).Take(Math.Clamp(take ?? 50, 1, 500)).Select(s => new
        { serviceNo = s.ServiceNo, ukscno = s.Unique, category = SkipLabel(s.Why), reason = s.Why })
    });
});

api.MapGet("/plans/{id}/download/{what}", (string id, string what) =>
{
    if (!Runner.Plans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var p = sp.Plan;
    var sb = new StringBuilder();
    if (what is "records" or "done")
    {
        sb.AppendLine(string.Join(",", p.Prms.Select(x => Csv(x.Name))));
        foreach (var it in what == "done" ? p.Items.Where(i => i.Done && !p.ToSend.Contains(i)) : p.ToSend) sb.AppendLine(string.Join(",", p.Prms.Select(x => Csv(SentValue(x, it)))));
    }
    else if (what == "skipped")
    {
        sb.AppendLine("service_no,unique_service_no,reason");
        foreach (var s in p.Skips.Where(s => p.FileName != null || !s.Done)) sb.AppendLine(string.Join(",", new[] { s.ServiceNo, s.Unique ?? "", s.Why }.Select(Csv)));
    }
    else return Results.NotFound();
    var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    return Results.File(bytes, "text/csv", $"monthly_{what}_{p.PushDate:yyyy-MM-dd}.csv");
});

api.MapPost("/plans/{id}/send", (string id, SendReq req) =>
{
    if (!Runner.Plans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    if (sp.Plan.ToSend.Count == 0) return Results.BadRequest(new { error = "Nothing to send." });
    if (req.ConfirmCount != sp.Plan.ToSend.Count) return Results.BadRequest(new { error = "The confirmed count does not match the preview." });
    lock (sp)
    {
        if (sp.Sent) return Results.Conflict(new { error = "This preview was already sent. Run Preview again to see what is left." });
        var job = Runner.StartSend(connStr, sp, out var error);
        if (job == null) return Results.Conflict(new { error });
        sp.Sent = true;
        return Results.Ok(new { jobId = job.Id });
    }
});

// ------------------------------------------------------------ hourly screen (setHourly)

api.MapGet("/hourly/fields", () => Results.Ok(HourlyPush.Fields.Select(f => new { name = f.Name, source = f.Source })));

api.MapPost("/hourly/preview", (HourlyPreviewReq req) =>
{
    if (!DateTime.TryParseExact(req.Date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var date))
        return Results.BadRequest(new { error = "Date must be yyyy-MM-dd." });
    if (req.Hour is < 0 or > 23) return Results.BadRequest(new { error = "Hour must be 0 to 23." });
    var job = Runner.StartHourlyPreview(connStr, date, req.Hour, req.Limit is > 0 ? req.Limit : null, req.IgnoreLog, req.Auto, out var error);
    return job == null ? Results.Conflict(new { error }) : Results.Ok(new { jobId = job.Id });
});

api.MapGet("/hourly/plans/{id}", (string id) =>
{
    if (!Runner.HPlans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var p = sp.Plan;
    return Results.Ok(new
    {
        planId = sp.Id, label = p.Label, date = p.Date.ToString("yyyy-MM-dd"), hour = p.Hour, endpoint = p.Endpoint, created = sp.Created, sent = sp.Sent,
        toSend = p.ToSend.Count, alreadySent = p.Items.Count(i => i.Done), eligible = p.Items.Count, skipped = p.Skips.Count, procRows = p.ProcRows,
        limit = p.Limit, ignoreLog = p.IgnoreLog, logReady = p.LogReady, quick = p.Quick, examined = p.Examined,
        skippedBreakdown = p.Skips.GroupBy(s => HourlySkipLabel(s.Why)).OrderByDescending(g => g.Count()).Select(g => new { reason = g.Key, count = g.Count() })
    });
});

api.MapGet("/hourly/plans/{id}/records", (string id, int? skip, int? take, string? q, string? which) =>
{
    if (!Runner.HPlans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var source = which == "done" ? sp.Plan.Items.Where(i => i.Done && !sp.Plan.ToSend.Contains(i)) : sp.Plan.ToSend;
    var rows = source.Where(i => Matches(q, i.ServiceNo, i.Unique, HV(i, "meterno"))).ToList();
    return Results.Ok(new
    {
        total = rows.Count,
        rows = rows.Skip(skip ?? 0).Take(Math.Clamp(take ?? 50, 1, 500)).Select(i => new
        {
            serviceNo = i.ServiceNo, unique = i.Unique, meterNo = HV(i, "meterno"), readAt = i.ReadAt, kwh = HV(i, "reading_kwh"), kvah = HV(i, "reading_kvah"),
            rmdKw = HV(i, "rmd_kw"), rmdKva = HV(i, "rmd_kva"), pf = HV(i, "pf"), alreadySent = i.Done
        })
    });
});

api.MapGet("/hourly/plans/{id}/records/{serviceNo}", (string id, string serviceNo) =>
{
    if (!Runner.HPlans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var it = sp.Plan.Items.FirstOrDefault(i => i.ServiceNo == serviceNo);
    if (it == null) return Results.NotFound(new { error = "Not in this preview." });
    return Results.Ok(new
    {
        serviceNo = it.ServiceNo, readAt = it.ReadAt,
        values = HourlyPush.Fields.Select(f => new { name = f.Name, sent = f.Name == "password" ? "********" : it.Values.GetValueOrDefault(f.Name) ?? "" }),
        xml = MonthlyPush.MaskPassword(it.Xml)
    });
});

api.MapGet("/hourly/plans/{id}/skipped", (string id, int? skip, int? take, string? q) =>
{
    if (!Runner.HPlans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var rows = sp.Plan.Skips.Where(s => Matches(q, s.ServiceNo, s.Unique, s.Why)).ToList();
    return Results.Ok(new
    {
        total = rows.Count,
        rows = rows.Skip(skip ?? 0).Take(Math.Clamp(take ?? 50, 1, 500)).Select(s => new { serviceNo = s.ServiceNo, unique = s.Unique, category = HourlySkipLabel(s.Why), reason = s.Why })
    });
});

api.MapGet("/hourly/plans/{id}/download/{what}", (string id, string what) =>
{
    if (!Runner.HPlans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    var p = sp.Plan;
    if (what == "xlsx")
    {
        // one workbook with everything the preview shows: what will be sent, what was sent before, what was skipped
        string[] Head() => new[] { "service_no", "reading_at (Date & Time)" }.Concat(HourlyPush.Fields.Select(f => f.Name)).ToArray();
        string[] Row(HourlyPush.HItem it) => new[] { it.ServiceNo, it.ReadAt }
            .Concat(HourlyPush.Fields.Select(f => f.Name == "password" ? "********" : it.Values.GetValueOrDefault(f.Name) ?? "")).ToArray();
        var send = new List<string[]> { Head() }; send.AddRange(p.ToSend.Select(Row));
        var done = new List<string[]> { Head() }; done.AddRange(p.Items.Where(i => i.Done && !p.ToSend.Contains(i)).Select(Row));
        var skipped = new List<string[]> { new[] { "service_no", "unique_service_no", "why", "details" } };
        skipped.AddRange(p.Skips.Select(s => new[] { s.ServiceNo, s.Unique ?? "", HourlySkipLabel(s.Why), s.Why }));
        var book = XlsxWriter.Build(new[] { ("To send", send), ("Already sent", done), ("Skipped", skipped) });
        return Results.File(book, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"hourly_preview_{p.Date:yyyy-MM-dd}_{p.Hour:00}.xlsx");
    }
    var sb = new StringBuilder();
    if (what is "records" or "done")
    {
        sb.AppendLine("service_no," + string.Join(",", HourlyPush.Fields.Select(f => Csv(f.Name))));
        foreach (var it in what == "done" ? p.Items.Where(i => i.Done && !p.ToSend.Contains(i)) : p.ToSend)
            sb.AppendLine(Csv(it.ServiceNo) + "," + string.Join(",", HourlyPush.Fields.Select(f => Csv(f.Name == "password" ? "********" : it.Values.GetValueOrDefault(f.Name) ?? ""))));
    }
    else if (what == "skipped")
    {
        sb.AppendLine("service_no,unique_service_no,reason");
        foreach (var s in p.Skips) sb.AppendLine(string.Join(",", new[] { s.ServiceNo, s.Unique ?? "", s.Why }.Select(Csv)));
    }
    else return Results.NotFound();
    var bytes = new UTF8Encoding(true).GetPreamble().Concat(Encoding.UTF8.GetBytes(sb.ToString())).ToArray();
    return Results.File(bytes, "text/csv", $"hourly_{what}_{p.Date:yyyy-MM-dd}_{p.Hour:00}.csv");
});

api.MapPost("/hourly/plans/{id}/send", (string id, SendReq req) =>
{
    if (!Runner.HPlans.TryGetValue(id, out var sp)) return Results.NotFound(new { error = "This preview has expired. Run Preview again." });
    if (sp.Plan.ToSend.Count == 0) return Results.BadRequest(new { error = "Nothing to send." });
    if (!sp.Plan.LogReady) return Results.BadRequest(new { error = "Cannot send: dbo.PushLog_Hourly does not exist. Run sql\\05_create_PushLog_Hourly.sql in SQL Server first." });
    if (req.ConfirmCount != sp.Plan.ToSend.Count) return Results.BadRequest(new { error = "The confirmed count does not match the preview." });
    lock (sp)
    {
        if (sp.Sent) return Results.Conflict(new { error = "This preview was already sent. Run Preview again to see what is left." });
        var job = Runner.StartHourlySend(connStr, sp, out var error);
        if (job == null) return Results.Conflict(new { error });
        sp.Sent = true;
        return Results.Ok(new { jobId = job.Id });
    }
});

// what was sent before: the hours of ONE reading date (only that date is read), newest hour first, with how many were accepted / failed
api.MapGet("/hourly/history/slots", (string date) =>
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d))
        return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();
    var list = new List<object>();
    using var cmd = new SqlCommand(@"SELECT ReadingHour, SUM(CASE WHEN Status='OK' THEN 1 ELSE 0 END), SUM(CASE WHEN Status='FAILED' THEN 1 ELSE 0 END)
FROM dbo.PushLog_Hourly WHERE ReadingDate=@d GROUP BY ReadingHour ORDER BY ReadingHour DESC", db);
    cmd.Parameters.AddWithValue("@d", d);
    try
    {
        using var r = cmd.ExecuteReader();
        while (r.Read()) list.Add(new { date, hour = (int)r.GetByte(0), ok = r.GetInt32(1), failed = r.GetInt32(2) });
    }
    catch (SqlException) { } // table not created yet
    return Results.Ok(list);
});

api.MapGet("/hourly/history", (string date, int hour, string? status, string? q, int? take) =>
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d))
        return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();
    var counts = new Dictionary<string, int>();
    var rows = new List<object>();
    using (var c = new SqlCommand("SELECT Status, COUNT(*) FROM dbo.PushLog_Hourly WHERE ReadingDate=@d AND ReadingHour=@h GROUP BY Status", db))
    {
        c.Parameters.AddWithValue("@d", d); c.Parameters.AddWithValue("@h", (byte)hour);
        using var r = c.ExecuteReader();
        while (r.Read()) counts[r.GetString(0)] = r.GetInt32(1);
    }
    using (var c = new SqlCommand(@"
SELECT TOP (@take) ServiceNo, UniqueServiceNo, MeterNo, ReadAt, Status, Detail, PushedOn, CASE WHEN Status='FAILED' THEN RequestXml END
FROM dbo.PushLog_Hourly
WHERE ReadingDate=@d AND ReadingHour=@h
  AND (@status IS NULL OR Status=@status)
  AND (@q IS NULL OR ServiceNo LIKE @like OR UniqueServiceNo LIKE @like OR MeterNo LIKE @like OR Detail LIKE @like)
ORDER BY PushedOn DESC, ServiceNo", db))
    {
        c.Parameters.AddWithValue("@take", Math.Clamp(take ?? 300, 1, 2000));
        c.Parameters.AddWithValue("@d", d); c.Parameters.AddWithValue("@h", (byte)hour);
        c.Parameters.AddWithValue("@status", string.IsNullOrEmpty(status) ? DBNull.Value : status);
        c.Parameters.AddWithValue("@q", string.IsNullOrWhiteSpace(q) ? DBNull.Value : q.Trim());
        c.Parameters.AddWithValue("@like", "%" + (q ?? "").Trim() + "%");
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var detail = r.IsDBNull(5) ? "" : r.GetString(5);
            rows.Add(new
            {
                serviceNo = r.GetString(0), unique = r.IsDBNull(1) ? null : r.GetString(1), meterNo = r.IsDBNull(2) ? null : r.GetString(2),
                readAt = r.IsDBNull(3) ? null : r.GetString(3), status = r.GetString(4), reply = detail, meaning = ReplyMeaning(detail),
                reason = r.GetString(4) == "FAILED" ? HourlyReason(detail, r.IsDBNull(7) ? null : r.GetString(7)) : "",
                pushedOn = r.GetDateTime(6)
            });
        }
    }
    return Results.Ok(new { counts, rows });
});

// the request XML of one meter is loaded only when its row is opened (it is ~2 KB per meter, too much to send with every list)
api.MapGet("/hourly/history/xml", (string date, int hour, string serviceNo) =>
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d))
        return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();
    using var c = new SqlCommand("SELECT RequestXml FROM dbo.PushLog_Hourly WHERE ReadingDate=@d AND ReadingHour=@h AND ServiceNo=@n", db);
    c.Parameters.AddWithValue("@d", d); c.Parameters.AddWithValue("@h", (byte)hour); c.Parameters.AddWithValue("@n", serviceNo);
    return Results.Ok(new { xml = c.ExecuteScalar() as string });
});

// ---- automatic runs (scheduler)

api.MapGet("/hourly/scheduler", () =>
{
    var ready = RunStore.Ready(connStr);
    var on = SchedulerSetting.IsOn(connStr);
    var now = DateTime.Now;
    var slot = HourlyScheduler.TargetSlot(now);   // the reading hour a run started now is for (the previous hour)
    var nextStart = now.Date.AddHours(now.Hour + 1);
    string next;
    if (!on) next = "off";
    else if (ready && !RunStore.HasRun(connStr, slot.Date, slot.Hour) && now.Minute < HourlyScheduler.WindowEnd) next = "now for the " + slot.ToString("yyyy-MM-dd HH:mm") + " readings";
    else next = nextStart.ToString("yyyy-MM-dd HH:mm") + " (for the " + nextStart.AddHours(-1).ToString("yyyy-MM-dd HH:mm") + " readings)";
    var a = Runner.Active is { Op: "hourly" } j ? new { label = j.PushDate, kind = j.Kind, index = j.Index, total = j.Total, pushed = j.Pushed, failed = j.Failed } : null;
    return Results.Ok(new { ready, on, minute = HourlyScheduler.Minute, windowEnd = HourlyScheduler.WindowEnd, next, serverTime = now.ToString("yyyy-MM-dd HH:mm:ss"), running = a });
});

api.MapPost("/hourly/scheduler", (SchedulerReq req) =>
{
    if (req.Enabled && !RunStore.Ready(connStr))
        return Results.BadRequest(new { error = "Cannot switch on: run sql\\05_create_PushLog_Hourly.sql and sql\\06_create_PushRun_Hourly.sql in SQL Server first." });
    SchedulerSetting.Set(connStr, req.Enabled);
    return Results.Ok(new { on = req.Enabled });
});

api.MapGet("/hourly/runs", (string? date, int? take) =>
{
    if (!RunStore.Ready(connStr)) return Results.Ok(new { ready = false, rows = Array.Empty<object>() });
    DateTime? only = null;
    if (!string.IsNullOrEmpty(date))
    {
        if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d0))
            return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
        only = d0;
    }
    var rows = RunStore.List(connStr, take ?? 72, only).Select(r => new
    {
        runId = r.RunId, date = r.ReadingDate.ToString("yyyy-MM-dd"), hour = r.ReadingHour, started = r.StartedOn, finished = r.FinishedOn, state = r.State,
        planned = r.Planned, alreadySent = r.AlreadySent, skipped = r.Skipped, accepted = r.Accepted, failed = r.Failed, replies = r.Replies, message = r.Message,
        sizeKb = r.SentBytes.HasValue ? Math.Round(r.SentBytes.Value / 1024.0, 1) : (double?)null
    });
    // for the date's summary box: how many DIFFERENT meters failed on that date (the same meter failing every hour counts once)
    var distinctFailed = only.HasValue ? RunStore.DistinctFailed(connStr, only.Value) : (int?)null;
    var distinctSent = only.HasValue ? RunStore.DistinctSent(connStr, only.Value) : (int?)null;   // different meters accepted on that date
    return Results.Ok(new { ready = true, rows, distinctFailed, distinctSent });
});

// Excel of what was sent for one date and hour: the meter's "Date & Time" from the table, the API reply and every value of the request
api.MapGet("/hourly/history/download", (string date, int hour, string? status, string? q) =>
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d))
        return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();
    var rows = new List<string[]>
    {
        new[] { "service_no", "unique_service_no", "meter_no", "Date & Time (from the table)", "outcome", "api_reply", "reason", "sent_on" }
            .Concat(HourlyPush.Fields.Select(f => f.Name)).ToArray()
    };
    using var c = new SqlCommand(@"
SELECT ServiceNo, UniqueServiceNo, MeterNo, ReadAt, Status, Detail, PushedOn, RequestXml
FROM dbo.PushLog_Hourly
WHERE ReadingDate=@d AND ReadingHour=@h
  AND (@status IS NULL OR Status=@status)
  AND (@q IS NULL OR ServiceNo LIKE @like OR UniqueServiceNo LIKE @like OR MeterNo LIKE @like OR Detail LIKE @like)
ORDER BY ReadAt, ServiceNo", db);
    c.Parameters.AddWithValue("@d", d); c.Parameters.AddWithValue("@h", (byte)hour);
    c.Parameters.AddWithValue("@status", string.IsNullOrEmpty(status) ? DBNull.Value : status);
    c.Parameters.AddWithValue("@q", string.IsNullOrWhiteSpace(q) ? DBNull.Value : q.Trim());
    c.Parameters.AddWithValue("@like", "%" + (q ?? "").Trim() + "%");
    using (var r = c.ExecuteReader())
        while (r.Read())
        {
            var sent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!r.IsDBNull(7))
            {
                try { foreach (var e in System.Xml.Linq.XDocument.Parse(r.GetString(7)).Descendants().Where(e => !e.HasElements)) sent[e.Name.LocalName] = e.Value; }
                catch (System.Xml.XmlException) { }
            }
            string S(int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            var why = S(4) == "FAILED" ? HourlyPush.FailReason(S(5), n => sent.GetValueOrDefault(n)) : "";
            rows.Add(new[] { S(0), S(1), S(2), S(3), S(4), S(5), why, r.GetDateTime(6).ToString("yyyy-MM-dd HH:mm:ss") }
                .Concat(HourlyPush.Fields.Select(f => sent.GetValueOrDefault(f.Name) ?? "")).ToArray());
        }
    var book = XlsxWriter.Build(new[] { ("Sent", rows) });
    return Results.File(book, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"hourly_sent_{d:yyyy-MM-dd}_{hour:00}.xlsx");
});

// Excel of every meter the vendor accepted in one calendar month, with all the values that were sent (dbo.PushData_Monthly).
// It is built from the database each time, so after each day's push the new meters are in the list (the list of the month grows).
// A meter that was accepted more than once in the month (resend) appears once, with its latest push.
api.MapGet("/history/month/download", (string month) =>
{
    if (!DateTime.TryParseExact(month, "yyyy-MM", null, System.Globalization.DateTimeStyles.None, out var first))
        return Results.BadRequest(new { error = "month must be yyyy-MM" });
    var to = first.AddMonths(1);
    using var db = new SqlConnection(connStr); db.Open();

    var dataCols = new List<string>();   // the parameter columns of PushData_Monthly (absent if sql\04 was never run)
    using (var c = new SqlCommand(@"SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME='PushData_Monthly'
  AND COLUMN_NAME NOT IN ('DataId','PushDate','ServiceNo','UniqueServiceNo','Outcome','Reply','PushedOn','RequestXml') ORDER BY ORDINAL_POSITION", db) { CommandTimeout = 120 })
    using (var r = c.ExecuteReader()) while (r.Read()) dataCols.Add(r.GetString(0));
    var hasData = dataCols.Count > 0;

    var head = new List<string> { "service_no", "unique_service_no", "push_date", "sent_on", "api_reply" };
    if (hasData) head.AddRange(dataCols);
    var rows = new List<string[]> { head.ToArray() };
    var select = "l.ServiceNo, l.UniqueServiceNo, l.PushDate, l.PushedOn, l.Detail" + string.Concat(dataCols.Select(n => ", d.[" + n.Replace("]", "]]") + "]"));
    using (var c = new SqlCommand($@"
WITH ok AS (SELECT *, ROW_NUMBER() OVER (PARTITION BY ServiceNo ORDER BY PushedOn DESC) AS rn
            FROM dbo.PushLog_Monthly WHERE PushDate>=@from AND PushDate<@to AND Status='OK')
SELECT {select}
FROM ok l
{(hasData ? "LEFT JOIN dbo.PushData_Monthly d ON d.PushDate=l.PushDate AND d.ServiceNo=l.ServiceNo" : "")}
WHERE l.rn=1
ORDER BY l.PushDate, l.ServiceNo", db) { CommandTimeout = 300 })
    {
        c.Parameters.AddWithValue("@from", first); c.Parameters.AddWithValue("@to", to);
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var row = new string[r.FieldCount];
            for (int i = 0; i < row.Length; i++)
                row[i] = r.IsDBNull(i) ? "" : r.GetValue(i) switch
                {
                    DateTime t => t.TimeOfDay == TimeSpan.Zero ? t.ToString("yyyy-MM-dd") : t.ToString("yyyy-MM-dd HH:mm:ss"),
                    var v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) ?? ""
                };
            rows.Add(row);
        }
    }

    var perDay = new List<string[]> { new[] { "push_date", "meters_accepted" } };
    using (var c = new SqlCommand("SELECT PushDate, COUNT(DISTINCT ServiceNo) FROM dbo.PushLog_Monthly WHERE PushDate>=@from AND PushDate<@to AND Status='OK' GROUP BY PushDate ORDER BY PushDate", db) { CommandTimeout = 120 })
    {
        c.Parameters.AddWithValue("@from", first); c.Parameters.AddWithValue("@to", to);
        using var r = c.ExecuteReader();
        while (r.Read()) perDay.Add(new[] { r.GetDateTime(0).ToString("yyyy-MM-dd"), r.GetInt32(1).ToString() });
    }
    var book = XlsxWriter.Build(new[] { ("Sent this month", rows), ("Per day", perDay) });
    return Results.File(book, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"monthly_sent_{first:yyyy-MM}.xlsx");
});


// ------------------------------------------------------------ month summary: unique meters sent / not sent (Monthly Run tab)
// "Sent" = the meter was accepted (Status OK) on any push date of the month. "Not sent" = a meter of the uploaded all-meters list
// that was not accepted: skipped / failed on its latest attempt, or never attempted (no row in dbo.PushLog_Monthly for the month).

// per meter (service number without spaces): the OK row if any, else the latest attempt
static Dictionary<string, (string Status, string? Detail, DateTime PushDate)> MonthBest(SqlConnection db, DateTime first)
{
    var d = new Dictionary<string, (string, string?, DateTime)>(StringComparer.Ordinal);
    using var cmd = new SqlCommand(@"
SELECT ServiceNo, Status, Detail, PushDate FROM (
  SELECT ServiceNo, Status, Detail, PushDate, ROW_NUMBER() OVER (PARTITION BY ServiceNo ORDER BY CASE WHEN Status='OK' THEN 0 ELSE 1 END, PushedOn DESC) rn
  FROM dbo.PushLog_Monthly WHERE PushDate>=@from AND PushDate<@to) x WHERE rn=1", db) { CommandTimeout = 120 };
    cmd.Parameters.AddWithValue("@from", first); cmd.Parameters.AddWithValue("@to", first.AddMonths(1));
    using var r = cmd.ExecuteReader();
    while (r.Read()) d[MeterList.Norm(r.GetString(0))] = (r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetDateTime(3));
    return d;
}

// Meters accepted (OK) in the month, by how they were sent: from an uploaded file (log text ends with MonthlyPush.FromFileMark) or from the
// preview / automatic run. A meter sent both ways is in both numbers; `total` counts it once.
static (int viaPreview, int viaFile, int total) MonthSources(SqlConnection db, DateTime first)
{
    var preview = new HashSet<string>(StringComparer.Ordinal); var file = new HashSet<string>(StringComparer.Ordinal);
    using var cmd = new SqlCommand(@"
SELECT ServiceNo, MAX(CASE WHEN Detail LIKE '%' + @mark THEN 1 ELSE 0 END), MAX(CASE WHEN Detail LIKE '%' + @mark THEN 0 ELSE 1 END)
FROM dbo.PushLog_Monthly WHERE PushDate>=@from AND PushDate<@to AND Status='OK' GROUP BY ServiceNo", db) { CommandTimeout = 120 };
    cmd.Parameters.AddWithValue("@mark", MonthlyPush.FromFileMark); cmd.Parameters.AddWithValue("@from", first); cmd.Parameters.AddWithValue("@to", first.AddMonths(1));
    using var r = cmd.ExecuteReader();
    while (r.Read())
    {
        var k = MeterList.Norm(r.GetString(0));
        if (r.GetInt32(1) == 1) file.Add(k);
        if (r.GetInt32(2) == 1) preview.Add(k);
    }
    return (preview.Count, file.Count, preview.Union(file).Count());
}

static string NotSentReason((string Status, string? Detail, DateTime PushDate)? b) => b switch
{
    null => "Not attempted yet (no reading for the closing day, or not pushed)",
    { Status: "SKIPPED" } x => SkipLabel(x.Detail ?? ""),
    { Status: "FAILED" } => "Rejected or failed when sent",
    _ => "Other"
};

// the all-meters file (path in appsettings.json "AllMetersFile"): read from disk, re-read automatically when the file changes
static MeterList.Data? TryList(string path, out string? error)
{
    try { error = null; return MeterList.Load(path); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Xml.XmlException)
    { error = ex is FileNotFoundException ? $"The all-meters file was not found: {path}" : $"The all-meters file could not be read ({path}): {ex.Message}"; return null; }
}

// The monthly push sends only the meters of the all-meters file. When the file cannot be read nothing is sent (an error is shown), never "everything".
HashSet<string>? AllowedServices(out string? error)
{
    var list = TryList(allMetersFile, out var e);
    error = e == null ? null : e + " - the monthly push only sends the meters of this file, so nothing can be previewed or sent until it can be read.";
    return list == null ? null : list.Meters.Select(m => MeterList.Norm(m.Service)).ToHashSet(StringComparer.Ordinal);
}

static bool ParseMonth(string date, out DateTime first)
{
    first = default;
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d)) return false;
    first = new DateTime(d.Year, d.Month, 1);
    return true;
}

api.MapGet("/monthly/summary", (string date) =>
{
    if (!ParseMonth(date, out var first)) return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();
    var best = MonthBest(db, first);
    var unique = best.Values.Count(v => v.Status == "OK");
    var (viaPreview, viaFile, _) = MonthSources(db, first);
    var list = TryList(allMetersFile, out var listError);
    if (list == null) return Results.Ok(new { month = first.ToString("yyyy-MM"), unique, viaPreview, viaFile, hasList = false, listError });
    int sentInList = 0;
    var reasons = new Dictionary<string, int>();
    foreach (var m in list.Meters)
    {
        if (best.TryGetValue(MeterList.Norm(m.Service), out var b))
        {
            if (b.Status == "OK") { sentInList++; continue; }
            var rs = NotSentReason(b); reasons[rs] = reasons.GetValueOrDefault(rs) + 1;
        }
        else { var rs = NotSentReason(null); reasons[rs] = reasons.GetValueOrDefault(rs) + 1; }
    }
    return Results.Ok(new
    {
        month = first.ToString("yyyy-MM"), unique, viaPreview, viaFile, hasList = true, listName = list.Name, listTotal = list.Meters.Count,
        sentInList, notSent = list.Meters.Count - sentInList,
        reasons = reasons.OrderByDescending(x => x.Value).Select(x => new { reason = x.Key, count = x.Value })
    });
});


// Excel of the meters in the list that were not sent in the month of ?date=, with the status, the reason and (when the meter got as far as being built)
// the API values as they would have been sent (dbo.PushData_Monthly). Meters never attempted have the API columns blank.
api.MapGet("/monthly/notsent/download", (string date) =>
{
    if (!ParseMonth(date, out var first)) return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    var list = TryList(allMetersFile, out var listError);
    if (list == null) return Results.BadRequest(new { error = listError });
    using var db = new SqlConnection(connStr); db.Open();
    var best = MonthBest(db, first);

    var dataCols = new List<string>();
    using (var c = new SqlCommand(@"SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA='dbo' AND TABLE_NAME='PushData_Monthly'
  AND COLUMN_NAME NOT IN ('DataId','PushDate','ServiceNo','UniqueServiceNo','Outcome','Reply','PushedOn','RequestXml') ORDER BY ORDINAL_POSITION", db) { CommandTimeout = 120 })
    using (var r = c.ExecuteReader()) while (r.Read()) dataCols.Add(r.GetString(0));

    // the values built for the latest non-accepted attempt of each meter
    var values = new Dictionary<string, string[]>(StringComparer.Ordinal);
    if (dataCols.Count > 0)
    {
        using var c = new SqlCommand($@"
WITH b AS (SELECT ServiceNo, PushDate, ROW_NUMBER() OVER (PARTITION BY ServiceNo ORDER BY PushedOn DESC) rn
           FROM dbo.PushLog_Monthly WHERE PushDate>=@from AND PushDate<@to AND Status<>'OK')
SELECT b.ServiceNo{string.Concat(dataCols.Select(n => ", d.[" + n.Replace("]", "]]") + "]"))}
FROM b JOIN dbo.PushData_Monthly d ON d.PushDate=b.PushDate AND d.ServiceNo=b.ServiceNo WHERE b.rn=1", db) { CommandTimeout = 300 };
        c.Parameters.AddWithValue("@from", first); c.Parameters.AddWithValue("@to", first.AddMonths(1));
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var row = new string[dataCols.Count];
            for (int i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i + 1) ? "" : Convert.ToString(r.GetValue(i + 1), System.Globalization.CultureInfo.InvariantCulture) ?? "";
            values[MeterList.Norm(r.GetString(0))] = row;
        }
    }

    var head = new List<string> { "dc", "service_no", "meter_no", "status", "reason", "detail", "last_push_date" };
    head.AddRange(dataCols);
    var rows = new List<string[]> { head.ToArray() };
    var reasons = new Dictionary<string, int>();
    foreach (var m in list.Meters.OrderBy(m => m.Dc, StringComparer.Ordinal).ThenBy(m => m.Service, StringComparer.Ordinal))
    {
        var key = MeterList.Norm(m.Service);
        (string Status, string? Detail, DateTime PushDate)? b = best.TryGetValue(key, out var bb) ? bb : null;
        if (b?.Status == "OK") continue;
        var reason = NotSentReason(b);
        reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
        var line = new List<string> { m.Dc, m.Service, m.MeterNo, b?.Status ?? "NOT ATTEMPTED", reason, b?.Detail ?? "", b?.PushDate.ToString("yyyy-MM-dd") ?? "" };
        line.AddRange(values.TryGetValue(key, out var v) ? v : new string[dataCols.Count].Select(_ => ""));
        rows.Add(line.ToArray());
    }
    var byReason = new List<string[]> { new[] { "reason", "meters" } };
    byReason.AddRange(reasons.OrderByDescending(x => x.Value).Select(x => new[] { x.Key, x.Value.ToString() }));
    var book = XlsxWriter.Build(new[] { ("Not sent", rows), ("By reason", byReason) });
    return Results.File(book, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"monthly_not_sent_{first:yyyy-MM}.xlsx");
});

// ------------------------------------------------------------ history screen

api.MapGet("/history/dates", () =>
{
    using var db = new SqlConnection(connStr); db.Open();
    using var cmd = new SqlCommand("SELECT DISTINCT TOP 90 PushDate FROM dbo.PushLog_Monthly ORDER BY PushDate DESC", db);
    using var r = cmd.ExecuteReader();
    var list = new List<string>();
    while (r.Read()) list.Add(r.GetDateTime(0).ToString("yyyy-MM-dd"));
    return Results.Ok(list);
});

api.MapGet("/history", (string date, string? status, string? q, int? take) =>
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d))
        return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();

    var counts = new Dictionary<string, int>();
    using (var c = new SqlCommand("SELECT Status, COUNT(*) FROM dbo.PushLog_Monthly WHERE PushDate=@d GROUP BY Status", db))
    {
        c.Parameters.AddWithValue("@d", d);
        using var r = c.ExecuteReader();
        while (r.Read()) counts[r.GetString(0)] = r.GetInt32(1);
    }

    var rows = new List<object>();
    using (var c = new SqlCommand(@"
SELECT TOP (@take) l.ServiceNo, l.UniqueServiceNo, l.Status, l.Detail, l.PushedOn,
       d.meter_no, d.closing_kwh, d.consumed_units, d.rmd_kva, d.scno,
       CASE WHEN d.DataId IS NULL THEN 0 ELSE 1 END AS hasData, d.status
FROM dbo.PushLog_Monthly l
LEFT JOIN dbo.PushData_Monthly d ON d.PushDate = l.PushDate AND d.ServiceNo = l.ServiceNo
WHERE l.PushDate = @d
  AND (@status IS NULL OR l.Status = @status)
  AND (@q IS NULL OR l.ServiceNo LIKE @like OR l.UniqueServiceNo LIKE @like OR d.meter_no LIKE @like OR l.Detail LIKE @like)
ORDER BY l.PushedOn DESC, l.ServiceNo", db))
    {
        c.Parameters.AddWithValue("@take", Math.Clamp(take ?? 300, 1, 2000));
        c.Parameters.AddWithValue("@d", d);
        c.Parameters.AddWithValue("@status", string.IsNullOrEmpty(status) ? DBNull.Value : status);
        c.Parameters.AddWithValue("@q", string.IsNullOrWhiteSpace(q) ? DBNull.Value : q.Trim());
        c.Parameters.AddWithValue("@like", "%" + (q ?? "").Trim() + "%");
        using var r = c.ExecuteReader();
        while (r.Read())
        {
            var detail = r.IsDBNull(3) ? "" : r.GetString(3);
            rows.Add(new
            {
                serviceNo = r.GetString(0), ukscno = r.IsDBNull(1) ? null : r.GetString(1), status = r.GetString(2), reply = detail,
                meaning = r.GetString(2) == "SKIPPED" ? SkipLabel(detail) : ReplyMeaning(detail), pushedOn = r.GetDateTime(4),
                meterNo = r.IsDBNull(5) ? null : r.GetString(5), closingKwh = r.IsDBNull(6) ? null : r.GetString(6),
                consumedUnits = r.IsDBNull(7) ? null : r.GetString(7), rmdKva = r.IsDBNull(8) ? null : r.GetString(8),
                scno = r.IsDBNull(9) ? null : r.GetString(9), hasData = r.GetInt32(10) == 1,
                sentStatus = r.IsDBNull(11) ? null : r.GetString(11)   // the status code that was sent (01, 09 ...)
            });
        }
    }
    return Results.Ok(new { counts, rows });
});

api.MapGet("/history/{date}/{serviceNo}", (string date, string serviceNo) =>
{
    if (!DateTime.TryParseExact(date, "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out var d))
        return Results.BadRequest(new { error = "date must be yyyy-MM-dd" });
    using var db = new SqlConnection(connStr); db.Open();
    using var c = new SqlCommand("SELECT * FROM dbo.PushData_Monthly WHERE PushDate=@d AND ServiceNo=@n", db);
    c.Parameters.AddWithValue("@d", d);
    c.Parameters.AddWithValue("@n", serviceNo);
    using var r = c.ExecuteReader();
    if (!r.Read()) return Results.Ok(new { found = false });
    var fixedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "DataId", "PushDate", "ServiceNo", "UniqueServiceNo", "Outcome", "Reply", "PushedOn", "OpeningKwh", "OpeningReadDate", "MdReadDate", "RequestXml" };
    var values = new List<object>();
    object? Cell(int i) => r.IsDBNull(i) ? null : r.GetValue(i);
    string? xml = null; object? openingKwh = null, openingDate = null, mdDate = null, outcome = null, reply = null, pushedOn = null;
    for (int i = 0; i < r.FieldCount; i++)
    {
        var name = r.GetName(i);
        switch (name.ToLowerInvariant())
        {
            case "requestxml": xml = r.IsDBNull(i) ? null : r.GetString(i); break;
            case "openingkwh": openingKwh = Cell(i); break;
            case "openingreaddate": openingDate = Cell(i); break;
            case "mdreaddate": mdDate = Cell(i); break;
            case "outcome": outcome = Cell(i); break;
            case "reply": reply = Cell(i); break;
            case "pushedon": pushedOn = Cell(i); break;
            default: if (!fixedCols.Contains(name)) values.Add(new { name, sent = Cell(i) }); break;
        }
    }
    return Results.Ok(new { found = true, outcome, reply, pushedOn, openingKwh, openingReadDate = openingDate, mdReadDate = mdDate, values, xml });
});

app.Run();

// ------------------------------------------------------------ helpers

static string? V(MonthlyPush.Item i, string name) => i.Values.TryGetValue(name, out var v) ? v : null;

static string SentValue(MonthlyPush.Param p, MonthlyPush.Item it) =>
    p.Name.Equals("password", StringComparison.OrdinalIgnoreCase) ? "********"
        : MonthlyPush.Quoted(p, it.Values.GetValueOrDefault(p.Name)) ?? "";

static bool Matches(string? q, params string?[] fields) =>
    string.IsNullOrWhiteSpace(q) || fields.Any(f => f != null && f.Contains(q.Trim(), StringComparison.OrdinalIgnoreCase));

static string Csv(string v) => v.Contains(',') || v.Contains('"') ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;

// plain-language labels for the staff
static string SkipLabel(string why)
{
    var w = why.ToLowerInvariant();
    if (w.StartsWith("not in the meter list")) return "Not in the meter list";
    if (w.StartsWith("no reading for")) return "No opening reading";
    if (w.StartsWith("no rmd")) return "No MD reading";
    if (w.StartsWith("increase") || w.StartsWith("consumption ")) return "Consumption increase above the limit";
    if (w.StartsWith("no consumed units")) return "No consumption from last month";
    if (w.StartsWith("closing <")) return "Closing reading below opening";
    if (w.StartsWith("rmd_")) return "MD value above the limit";
    if (w.StartsWith("no valid 9-digit")) return "No valid unique service number";
    if (w.StartsWith("service not found")) return "Service not in ServiceDetails";
    if (w.StartsWith("opening or closing")) return "kWh reading missing";
    if (w.StartsWith("file:")) return w.Contains("no value for") ? "Value missing in the file" : w.Contains("repeats") ? "Repeated in the file" : "Invalid value in the file";
    return "Other";
}

static string? HV(HourlyPush.HItem i, string name) => i.Values.TryGetValue(name, out var v) ? v : null;

static string HourlySkipLabel(string why)
{
    var w = why.ToLowerInvariant();
    if (w.StartsWith("not in the meter list")) return "Not in the meter list";
    if (w.StartsWith("latest reading is at")) return "Latest reading is outside the chosen hour";
    if (w.StartsWith("no reading at") || w.StartsWith("no reading for")) return "No reading in this hour";
    if (w.StartsWith("no value in the reading")) return "Value missing in the reading";
    if (w.StartsWith("rmd_")) return "MD value above the limit (junk reading)";
    if (w.StartsWith("no date & time")) return "No Date & Time in the reading";
    if (w.StartsWith("no valid 9-digit")) return "No valid unique service number";
    if (w.StartsWith("service not found")) return "Service not in ServiceDetails";
    return "Other";
}

// reason a stored hourly record failed, worked out from the reply and the request XML saved with it
static string HourlyReason(string reply, string? xml)
{
    var sent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    if (!string.IsNullOrEmpty(xml))
    {
        try { foreach (var e in System.Xml.Linq.XDocument.Parse(xml).Descendants().Where(e => !e.HasElements)) sent[e.Name.LocalName] = e.Value; }
        catch (System.Xml.XmlException) { }
    }
    return HourlyPush.FailReason(reply, n => sent.GetValueOrDefault(n));
}

static FailRow[] FailuresOf(Job j) { lock (j.Failures) return j.Failures.ToArray(); }

static string ReplyMeaning(string reply)
{
    if (reply.Equals("Successful", StringComparison.OrdinalIgnoreCase)) return "Accepted - new record";
    if (reply.Contains("already updated", StringComparison.OrdinalIgnoreCase)) return "Accepted - record already existed";
    if (Regex.IsMatch(reply, @"^(un-?successful|fail|error)|ORA-\d+", RegexOptions.IgnoreCase)) return "Rejected by the API";
    if (reply.StartsWith("HTTP", StringComparison.OrdinalIgnoreCase)) return "Server error";
    return "";
}

record PreviewReq(string Date, int? Limit, bool IgnoreLog, bool Auto = false, string? OpeningId = null);
record HourlyPreviewReq(string Date, int Hour, int? Limit, bool IgnoreLog, bool Auto = false);
record SendReq(int ConfirmCount);
record SchedulerReq(bool Enabled);
