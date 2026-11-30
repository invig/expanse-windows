using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Expanse;
using Expanse.Native;

// Recovery must remember where a window was, and must not store its title.
//
// Originals.Save is the only writer of originals.json. Every caller passes the open
// canvas windows through it:
//   Canvas.Lift, Canvas.Commit (return from the canvas), Canvas.PlaceOne (first move
//   and maximised restore), Canvas.HandOver.
// Restore, RestoreFromFile, and Adopt read the file back. They match on the handle
// and the saved position (and the maximised flag). They never read the title.
// Those three are not executed here: Restore and RestoreFromFile call user32 before
// they use the record. Adopt is the reader these tests run.
//
// Run: dotnet run --project src/Originals.Tests
// The run fails while a window title is still written into the recovery file.

string dataHome = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "expanse-originals-tests-" + Guid.NewGuid().ToString("N")));
Directory.CreateDirectory(dataHome);
Environment.SetEnvironmentVariable("XDG_DATA_HOME", dataHome);

string file = Path.Combine(Log.Folder, "originals.json");
string? previous = File.Exists(file) ? File.ReadAllText(file) : null;
int failures = 0, passes = 0;

try
{
    RecoveryFileOmitsWindowTitles();
}
finally
{
    try
    {
        if (previous == null)
        {
            if (File.Exists(file)) File.Delete(file);
        }
        else File.WriteAllText(file, previous);
    }
    catch (IOException e)
    {
        Console.Error.WriteLine($"could not restore {file}: {e.Message}");
    }
}

Console.WriteLine(failures == 0
    ? $"ok {passes}"
    : $"{passes} passed, {failures} failed");
return failures == 0 ? 0 : 1;

void Expect(string name, bool ok, string detail)
{
    if (ok) { passes++; Console.WriteLine($"PASS {name}"); return; }
    failures++;
    Console.WriteLine($"FAIL {name}: {detail}");
}

void RecoveryFileOmitsWindowTitles()
{
    const string memo = "Q4 board memo Project Falcon acquisition terms";
    const string mail = "RE: Salary review for Avery Cole do not forward";
    const string quoted = "Contract \"Falcon\" draft for Avery Cole";
    const string unmoved = "Untitled scratch pad that was never moved";

    var memoWindow = Window(0x4A1B0001, memo, new RECT(120, 340, 900, 980));
    var mailWindow = Window(0x4A1B0002, mail, new RECT(-40, 800, 600, 1400), restoredByUs: true);
    var quotedWindow = Window(0x4A1B0003, quoted, new RECT(15, 60, 400, 500));
    var unmovedWindow = Window(0x4A1B0004, unmoved, original: null);

    Originals.Save([memoWindow, mailWindow, quotedWindow, unmovedWindow]);

    Expect("recovery file is written", File.Exists(file), $"{file} was not written");
    if (!File.Exists(file)) return;

    string text = File.ReadAllText(file);
    byte[] bytes = File.ReadAllBytes(file);
    Console.WriteLine("--- originals.json ---");
    Console.WriteLine(text);
    Console.WriteLine("--- end ---");

    foreach (var (name, title) in new[] { ("memo", memo), ("mail", mail), ("quoted", quoted), ("unmoved", unmoved) })
    {
        string? found = TitleLeak(text, bytes, title);
        Expect($"recovery file omits {name} title", found == null,
            found == null ? "" : $"title text is in {file}: {found}");
    }

    var restored = new[]
    {
        Window(memoWindow.Hwnd, "", original: null),
        Window(mailWindow.Hwnd, "", original: null),
        Window(quotedWindow.Hwnd, "", original: null),
        Window(unmovedWindow.Hwnd, "", original: null),
    };
    Originals.Adopt(restored);

    Expect("memo position restored by handle",
        restored[0].Original is RECT m && m.Left == 120 && m.Top == 340,
        $"original {restored[0].Original?.ToString() ?? "none"}");
    Expect("mail position restored by handle",
        restored[1].Original is RECT a && a.Left == -40 && a.Top == 800,
        $"original {restored[1].Original?.ToString() ?? "none"}");
    Expect("quoted position restored by handle",
        restored[2].Original is RECT q && q.Left == 15 && q.Top == 60,
        $"original {restored[2].Original?.ToString() ?? "none"}");
    Expect("maximised flag restored by handle",
        restored[1].Maximised && restored[1].RestoredByUs && !restored[0].Maximised && !restored[0].RestoredByUs,
        $"mail maximised {restored[1].Maximised} restoredByUs {restored[1].RestoredByUs}; memo maximised {restored[0].Maximised}");
    Expect("window that was not moved is absent",
        restored[3].Original == null,
        $"original {restored[3].Original?.ToString() ?? "none"}");

    // A later save of other windows must not leave the earlier titles on disk.
    const string later = "Notes from the Monday planning session";
    var laterWindow = Window(0x4A1B0005, later, new RECT(8, 9, 10, 11));
    Originals.Save([laterWindow]);
    text = File.ReadAllText(file);
    bytes = File.ReadAllBytes(file);
    foreach (var (name, title) in new[] { ("memo", memo), ("mail", mail), ("quoted", quoted), ("later", later) })
    {
        string? found = TitleLeak(text, bytes, title);
        Expect($"recovery file omits {name} title after the next save", found == null,
            found == null ? "" : $"title text is in {file}: {found}");
    }
    var laterRestored = Window(laterWindow.Hwnd, "", original: null);
    Originals.Adopt([laterRestored]);
    Expect("later position restored by handle",
        laterRestored.Original is RECT l && l.Left == 8 && l.Top == 9,
        $"original {laterRestored.Original?.ToString() ?? "none"}");
}

// A stored string that contains the title, or a long slice of it (so a truncated
// title still counts). Hashes do not contain these phrases.
static string? TitleLeak(string text, byte[] bytes, string title)
{
        foreach (var candidate in TextForms(text).Concat(EncodingForms(bytes)))
    {
        if (candidate.Contains(title, StringComparison.OrdinalIgnoreCase))
            return Show(candidate);
        foreach (var slice in Slices(title, 24))
        {
            if (slice.Contains('"') || slice.Contains('\\')) continue;
            if (candidate.Contains(slice, StringComparison.OrdinalIgnoreCase))
                return Show(candidate);
        }
    }
    return null;
}

static IEnumerable<string> TextForms(string text)
{
    yield return text;
    JsonDocument doc;
    try { doc = JsonDocument.Parse(text); }
    catch (JsonException) { yield break; }
    using (doc)
    {
        foreach (var s in Strings(doc.RootElement)) yield return s;
    }
}

static IEnumerable<string> Strings(JsonElement element)
{
    switch (element.ValueKind)
    {
        case JsonValueKind.String:
            yield return element.GetString() ?? "";
            break;
        case JsonValueKind.Array:
            foreach (var item in element.EnumerateArray())
                foreach (var s in Strings(item)) yield return s;
            break;
        case JsonValueKind.Object:
            foreach (var prop in element.EnumerateObject())
                foreach (var s in Strings(prop.Value)) yield return s;
            break;
    }
}

static IEnumerable<string> EncodingForms(byte[] bytes)
{
    yield return Encoding.UTF8.GetString(bytes);
    yield return Encoding.Unicode.GetString(bytes);
}

static IEnumerable<string> Slices(string title, int length)
{
    if (title.Length <= length) { yield return title; yield break; }
    for (int i = 0; i + length <= title.Length; i += 8)
        yield return title.Substring(i, length);
    yield return title[^length..];
}

static string Show(string value)
{
    string oneLine = value.Replace("\r", "\\r").Replace("\n", "\\n");
    return oneLine.Length <= 240 ? oneLine : oneLine[..240] + "...";
}

static CanvasWindow Window(nint hwnd, string title, RECT? original, bool restoredByUs = false)
{
    var window = (CanvasWindow)RuntimeHelpers.GetUninitializedObject(typeof(CanvasWindow));
    Set(window, "Hwnd", hwnd);
    Set(window, "Owned", new List<CanvasWindow>());
    Set(window, "App", "");
    Set(window, "AppPath", "");
    Set(window, "Class", "");
    Set(window, "AppName", "");
    window.Title = title;
    window.Original = original;
    window.RestoredByUs = restoredByUs;
    return window;
}

static void Set(object target, string name, object? value) =>
    target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
        .SetValue(target, value);
