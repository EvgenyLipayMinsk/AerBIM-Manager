using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using AerBIM.Manager.Core.Clashes;

internal static class ClashFolderSmoke
{
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); }

    private static bool Throws<T>(Action action) where T : Exception
    {
        try { action(); return false; }
        catch (T) { return true; }
    }

    private static ModelClash Clash(string key) => new ModelClash { Key = key, Name = key };

    private static ModelClashResult Result(string at, params string[] keys) =>
        new ModelClashResult { CheckedAt = at, ScopeName = "Вся модель", Clashes = keys.Select(Clash).ToList() };

    public static void Run(string output)
    {
        Paths(output);
        Users(output);
        Migration(output);
        Marks(output);
        Import(output);
    }

    private static void Paths(string output)
    {
        const string unc = @"\\server\share\Проект\Модель.rvt", drive = @"P:\Проект\Модель.rvt";
        Check(ClashFolder.IsFilePath(unc) && ClashFolder.IsFilePath(drive), "File paths rejected");
        foreach (string path in new[] { "BIM 360://Проект/Модель.rvt", "Autodesk Docs://P/M.rvt", "RSN://host/Модель.rvt", "Проект1", "", null })
            Check(!ClashFolder.IsFilePath(path), "Not a file path: " + path);
        Check(ClashFolder.SharedStore(unc) == @"\\server\share\Проект\AerBIM Manager Коллизии\Модель\Модель.json", "UNC store");
        Check(ClashFolder.SharedStore(drive) == @"P:\Проект\AerBIM Manager Коллизии\Модель\Модель.json", "Drive store");
        Check(ClashFolder.NavisFolderFor(drive) == @"P:\Проект\AerBIM Manager Коллизии\Navisworks", "Navisworks folder");

        string profile = Path.Combine(output, "paths-profile"), share = Path.Combine(output, "paths-share");
        Directory.CreateDirectory(share);
        string model = Path.Combine(share, "Модель.rvt");
        ClashLocation location = ClashFolder.Resolve(model, model, null, profile);
        Check(location.Shared && location.Reason == "" && location.Store == ClashFolder.SharedStore(model) &&
            location.ProfileStore == ModelClashStore.PathFor(model, profile), "Shared location");
        Check(Directory.GetFileSystemEntries(share).Length == 0, "Opening created files");
        Check(ClashFolder.IsStoreOf(model, location.Store, profile) && ClashFolder.IsStoreOf(model, location.ProfileStore, profile) &&
            !ClashFolder.IsStoreOf(Path.Combine(share, "Другая.rvt"), location.Store, profile), "Store owner");
        foreach (var fallback in new[]
        {
            ClashFolder.Resolve("Проект1", null, "модель не сохранена", profile),
            ClashFolder.Resolve("RSN://host/M.rvt", "RSN://host/M.rvt", null, profile),
            ClashFolder.Resolve(model, Path.Combine(share, "нет", "M.rvt"), null, profile),
        })
            Check(!fallback.Shared && fallback.Reason.Length > 0 && fallback.Store == fallback.ProfileStore && fallback.NavisFolder == null,
                "Fallback location");

        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User, FileSystemRights.CreateFiles, AccessControlType.Deny);
        DirectorySecurity security = Directory.GetAccessControl(share);
        security.AddAccessRule(rule);
        Directory.SetAccessControl(share, security);
        try { Check(!ClashFolder.Resolve(model, model, null, profile).Shared, "Read-only folder used as shared"); }
        finally
        {
            security.RemoveAccessRule(rule);
            Directory.SetAccessControl(share, security);
        }

        Check(Throws<DirectoryNotFoundException>(() => ClashFolder.EnsureFolder(ClashFolder.SharedStore(Path.Combine(share, "нет", "M.rvt")))) &&
            !Directory.Exists(Path.Combine(share, "нет")), "Vanished model folder was recreated");
        Console.WriteLine("PASS: clash folder for UNC, drive, cloud and RSN paths, lazy creation, read-only and missing folders");
    }

    private static void Users(string output)
    {
        string share = Path.Combine(output, "users");
        Directory.CreateDirectory(share);
        string a = ClashFolder.SharedStore(Path.Combine(share, "А.rvt")), ab = ClashFolder.SharedStore(Path.Combine(share, "А.Б.rvt"));
        var warnings = new List<string>();
        ModelClashStore.SaveOwn(a, "ivan.petrov", Result("2026-12-23 10:00:00.000", "1"));
        ModelClashStore.SaveOwn(a, "Анна", Result("2026-12-23 11:00:00.000", "2"));
        ModelClashStore.SaveOwn(a, "Б.ivan", Result("2026-12-23 09:00:00.000", "3"));
        ModelClashStore.SaveOwn(ab, "ivan", Result("2026-12-23 12:00:00.000", "4")); // то же имя файла, что у «А» и «Б.ivan»

        List<ModelClashFile> mine = ModelClashStore.Results(a, "ivan.petrov", warnings);
        Check(mine.Count == 3 && mine[0].Own && mine[0].Result.Clashes[0].Key == "1" && mine[1].Result.CheckedBy == "Анна" &&
            mine[2].Result.CheckedBy == "Б.ivan", "Own first, then newest");
        Check(ModelClashStore.Results(a, "Пётр", warnings)[0].Result.CheckedBy == "Анна", "Newest result by default");
        List<ModelClashFile> other = ModelClashStore.Results(ab, "ivan", warnings);
        Check(other.Count == 1 && other[0].Result.Clashes[0].Key == "4", "Models with a common name start were mixed");

        ModelClashStore.SaveOwn(a, "Анна", Result("2026-12-23 13:00:00.000", "5"));
        Check(ModelClashStore.Results(a, "ivan.petrov", warnings).Count == 3 &&
            ModelClashStore.Results(a, "ivan.petrov", warnings)[0].Result.Clashes[0].Key == "1" && warnings.Count == 0,
            "Another user's check replaced mine");
        Console.WriteLine("PASS: separate results per user, dotted user and model names");
    }

    private static void Migration(string output)
    {
        string profile = Path.Combine(output, "migration-profile"), share = Path.Combine(output, "migration-share");
        Directory.CreateDirectory(share);
        string model = Path.Combine(share, "Модель.rvt");
        ClashLocation location = ClashFolder.Resolve(model, model, null, profile);
        ModelClashStore.Save(location.ProfileStore, Result("2026-12-20 10:00:00.000", "one", "two"));
        ClashReport old = ModelClashStore.ToReport(location.ProfileStore, ModelClashStore.Read(location.ProfileStore));
        foreach (ClashItem item in old.Items)
        {
            item.Status = ClashStatus.InWork; item.ChangedBy = "Анна"; item.ChangedAt = "2026-12-20 11:00:00.000";
            ClashStatusStore.Save(item);
        }
        ClashStatusStore.SetScreenshot(old.Items[0], new byte[] { 1, 2, 3 });
        string oldMarks = File.ReadAllText(ClashStatusStore.SidecarOf(location.ProfileStore));

        // Коллега уже отметил вторую коллизию позже — его отметка главнее.
        ClashItem newer = ModelClashStore.ToReport(location.Store, Result("2026-12-20 10:00:00.000", "two")).Items[0];
        newer.Status = ClashStatus.Passed; newer.ChangedBy = "Пётр"; newer.ChangedAt = "2026-12-21 10:00:00.000";
        ClashStatusStore.Save(newer);

        var warnings = new List<string>();
        ModelClashStore.TransferFromProfile(location, "Анна", warnings);
        ModelClashStore.TransferFromProfile(location, "Анна", warnings);
        List<ModelClashFile> results = ModelClashStore.Results(location.Store, "Анна", warnings);
        Check(results.Count == 1 && results[0].Own && results[0].Result.Clashes.Count == 2 && warnings.Count == 0, "Result not transferred");
        ClashReport moved = ModelClashStore.ToReport(location.Store, results[0].Result, "Анна");
        Check(moved.Warnings.Count == 0 && moved.Items[0].Status == ClashStatus.InWork && moved.Items[1].Status == ClashStatus.Passed &&
            moved.Items[1].ChangedBy == "Пётр", "Marks not merged");
        Check(moved.Items[0].ScreenshotPath.StartsWith(Path.GetDirectoryName(location.Store)) &&
            File.ReadAllBytes(moved.Items[0].ScreenshotPath).Length == 3, "Screenshot not transferred");
        Check(!File.ReadAllText(ClashStatusStore.SidecarOf(location.Store)).Contains(share.Replace("\\", "\\\\")), "Absolute path in shared marks");
        Check(File.Exists(location.ProfileStore) && File.ReadAllText(ClashStatusStore.SidecarOf(location.ProfileStore)) == oldMarks,
            "Old files changed");
        Console.WriteLine("PASS: transfer of the profile result, marks and screenshots into the shared folder");
    }

    private static void Marks(string output)
    {
        string share = Path.Combine(output, "marks");
        Directory.CreateDirectory(share);
        string store = ClashFolder.SharedStore(Path.Combine(share, "Модель.rvt"));
        ModelClashResult result = Result("2026-12-23 10:00:00.000", "c");
        ClashItem Load() => ModelClashStore.ToReport(store, result, "Анна").Items[0];
        void Set(ClashItem item, ClashStatus status, string by, string at, string expected)
        {
            item.Status = status; item.ChangedBy = by; item.ChangedAt = at;
            ClashStatusStore.Save(item, expected);
        }

        ClashItem anna = Load(), ivan = Load();
        Set(ivan, ClashStatus.InWork, "Иванов", "2026-12-23 12:40:00.000", "");
        string before = File.ReadAllText(ClashStatusStore.SidecarOf(store));
        ClashConflictException conflict = null;
        try { Set(anna, ClashStatus.Fixed, "Анна", "2026-12-23 12:41:00.000", ""); }
        catch (ClashConflictException ex) { conflict = ex; }
        Check(conflict != null && conflict.By == "Иванов" && conflict.Status == ClashStatus.InWork &&
            conflict.Message.Contains("12:40") && conflict.Message.Contains("В работе"), "Conflict not reported");
        Check(File.ReadAllText(ClashStatusStore.SidecarOf(store)) == before, "Conflicting mark was overwritten");
        Set(anna, ClashStatus.Fixed, "Анна", "2026-12-23 12:42:00.000", conflict.At); // повтор
        Set(anna, ClashStatus.InWork, "Анна", "2026-12-23 12:43:00.000", ""); // своя отметка не конфликт
        Set(anna, ClashStatus.New, "Анна", "2026-12-23 12:44:00.000", "2026-12-23 12:43:00.000");
        Check(Load().Status == ClashStatus.New && Load().ChangedBy == "Анна", "Reset to New must stay visible");

        Set(anna, ClashStatus.Fixed, "Анна", "2026-12-23 09:00:00.000", null);
        Check(Load().Status == ClashStatus.New && Load().Description == ModelClashStore.FoundAgain &&
            !Load().FixedByOtherFoundAgain, "Own fixed clash must be reopened");
        Set(anna, ClashStatus.Fixed, "Иванов", "2026-12-23 09:00:00.000", null);
        Check(Load().Status == ClashStatus.Fixed && Load().FixedByOtherFoundAgain && Load().Description.Contains("Иванов") &&
            Load().Description.Contains("не синхронизирована"), "Colleague's fixed clash was reset");

        string stamp = ClashStatusStore.Stamp(new[] { store });
        using (new FileStream(ClashStatusStore.SidecarOf(store), FileMode.Open, FileAccess.Read, FileShare.None))
            Check(Throws<IOException>(() => Set(anna, ClashStatus.InWork, "Анна", "2026-12-23 13:00:00.000", null)),
                "Locked file: the failure was hidden");
        Check(ClashStatusStore.Stamp(new[] { store }) == stamp, "Locked file changed");
        Set(anna, ClashStatus.InWork, "Анна", "2026-12-23 13:01:00.000", null);
        Check(ClashStatusStore.Stamp(new[] { store }) != stamp, "Change not noticed");
        Console.WriteLine("PASS: mark conflicts, reset marks, own and colleague's Fixed, locked status file");
    }

    private static void Import(string output)
    {
        string source = Path.Combine(output, "import-source"), navis = Path.Combine(output, "import-share", "Navisworks");
        Directory.CreateDirectory(Path.Combine(source, "Отчёт_files"));
        File.WriteAllBytes(Path.Combine(source, "Отчёт_files", "cd1.jpg"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(output, "outside.jpg"), new byte[] { 2 });
        string report = Path.Combine(source, "Отчёт.html");
        string Row(string name, string image) => $"<tr class=\"contentRow\"><td>{name}</td><td><img src=\"{image}\"></td></tr>";
        string Html(string extra) => "<table><tr><td>Наименование конфликта</td><td>Изображение</td></tr>" +
            Row("Конфликт1", "%D0%9E%D1%82%D1%87%D1%91%D1%82_files/cd1.jpg") + Row("Конфликт2", "../outside.jpg") + extra + "</table>";
        File.WriteAllText(report, Html(""));
        ClashItem item = NavisReportReader.Read(new[] { report }).Items[0];
        item.Status = ClashStatus.InWork; item.ChangedBy = "Анна"; item.ChangedAt = "2026-12-23 10:00:00.000";
        ClashStatusStore.SetScreenshot(item, new byte[] { 3, 4 });
        ClashStatusStore.Save(item);

        var now = new DateTime(2026, 12, 23);
        string copy = ClashFolder.ImportReport(report, navis, now);
        Check(copy == Path.Combine(navis, "Отчёт", "Отчёт.html") && File.ReadAllText(copy) == File.ReadAllText(report), "Report not copied");
        ClashReport opened = NavisReportReader.Read(new[] { copy });
        ClashStatusStore.Load(opened);
        Check(opened.Items[0].ImagePath == Path.Combine(navis, "Отчёт", "Отчёт_files", "cd1.jpg") &&
            opened.Items[0].Status == ClashStatus.InWork && File.ReadAllBytes(opened.Items[0].ScreenshotPath).Length == 2 &&
            opened.Items[0].ScreenshotPath.StartsWith(navis), "Images or marks not copied");
        Check(!File.Exists(Path.Combine(navis, "outside.jpg")), "Link outside the report folder was followed");

        item.Status = ClashStatus.Fixed; item.ChangedAt = "2026-12-23 11:00:00.000";
        ClashStatusStore.Save(item);
        Check(ClashFolder.ImportReport(report, navis, now) == copy, "Same report copied twice");
        ClashStatusStore.Load(opened);
        Check(opened.Items[0].Status == ClashStatus.Fixed, "Marks not merged into the existing copy");

        File.WriteAllText(report, Html("<tr><td>новая</td></tr>"));
        string dated = ClashFolder.ImportReport(report, navis, now);
        Check(dated == Path.Combine(navis, "Отчёт 2026-12-23", "Отчёт.html") && File.ReadAllText(copy) != File.ReadAllText(dated),
            "Different report overwrote the existing one");
        File.WriteAllText(report, Html("<tr><td>ещё</td></tr>"));
        using (new FileStream(Path.Combine(source, "Отчёт_files", "cd1.jpg"), FileMode.Open, FileAccess.Read, FileShare.None))
            Check(Throws<IOException>(() => ClashFolder.ImportReport(report, navis, now)), "Unreadable image ignored");
        Check(Directory.GetFileSystemEntries(navis).Length == 2, "Interrupted copy left files");
        Console.WriteLine("PASS: report import with images and marks, repeated and changed reports, interrupted copy");
    }
}
