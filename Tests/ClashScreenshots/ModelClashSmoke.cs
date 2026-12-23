using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AerBIM.Manager.Core.Clashes;

internal static class ModelClashSmoke
{
    private static void Check(bool value, string label) { if (!value) throw new Exception(label); }

    private static ModelClash Clash(string key, string name) => new ModelClash
    {
        Key = key, Name = name, Test = "Самопересечения", Group = "Трубы × Стены", DepthMm = 34.6,
        Point = new[] { 1.5, -2.25, 3 }, BoxMin = new[] { 1.0, -3, 2 }, BoxMax = new[] { 2.0, -1.5, 4 },
        A = new ModelClashSide { Id = 123, File = "Модель", Category = "Трубы" },
        B = new ModelClashSide { Id = 456, File = "АР", Category = "Стены", LinkUniqueId = "link-1" },
    };

    public static void Run(string output)
    {
        Check(ModelClashStore.PairKey("a", "b", "") == ModelClashStore.PairKey("b", "a", null), "Self pair key is not ordered");
        Check(ModelClashStore.PairKey("b", "a", "l") != ModelClashStore.PairKey("a", "b", "l"), "Link pair sides were swapped");
        Check(ModelClashStore.PairKey("a", "b", "l1") != ModelClashStore.PairKey("a", "b", "l2"), "Link instances share a key");
        Check(ModelClashStore.PairKey("a", "b", "l") != ModelClashStore.PairKey("a", "b", ""), "Link and self keys collide");

        string folder = Path.Combine(output, "model");
        string path = ModelClashStore.PathFor(@"C:\Projects\Модель.rvt", folder);
        Check(string.Equals(path, ModelClashStore.PathFor(@"c:\projects\МОДЕЛЬ.rvt", folder), StringComparison.OrdinalIgnoreCase),
            "Store path depends on letter case");
        Check(path != ModelClashStore.PathFor(@"C:\Other\Модель.rvt", folder), "Same file names share a result");
        Check(Path.GetFileName(path).StartsWith("Модель_"), "Store name");
        Check(Path.GetDirectoryName(ModelClashStore.PathFor("BIM 360://Project/Model: A?.rvt", folder)) == folder, "Cloud path escaped the folder");
        Check(ModelClashStore.Read(path) == null, "Missing result must be null");

        var result = new ModelClashResult
        {
            CheckedAt = "2026-12-23 10:00:00.000", Model = "Модель", ScopeName = "Вся модель", Complete = true,
            FailedPairs = 2, NoSolidElements = 3, Against = new List<string> { "текущая модель", "АР" },
            Warnings = new List<string> { "предупреждение" }, SkippedElements = 1500, BooleanFailedPairs = 1,
            Skipped = new List<ModelClashSkipped> { new ModelClashSkipped
            {
                Reason = ModelClashSkipped.NoSolids,
                Element = new ModelClashSide { Id = 789, File = "АР", LinkUniqueId = "link-1", Family = "Семейство", Type = "Тип" },
            } },
            FailedList = new List<ModelClashPair> { new ModelClashPair
            {
                A = new ModelClashSide { Id = 1 }, B = new ModelClashSide { Id = 2, LinkUniqueId = "link-1" },
            } },
            Settings = new ModelClashSettings
            {
                Scope = ModelClashScope.Selection, CheckSelf = false, ToleranceMm = 2.5, ViewUniqueId = "view-1",
                LinkUniqueIds = new List<string> { "link-1" }, HostGroups = new List<string> { "pipes" },
                LinkGroups = new List<string> { "walls", "floors" },
            },
            Clashes = new List<ModelClash> { Clash("old", "Коллизия 1"), Clash("new", "Коллизия 2"), Clash("fake", "Коллизия 3") },
        };
        ModelClashStore.Save(path, result);
        ModelClashStore.Save(path, result);
        ModelClashResult read = ModelClashStore.Read(path);
        Check(read.Settings.Scope == ModelClashScope.Selection && !read.Settings.CheckSelf && read.Settings.ToleranceMm == 2.5 &&
            read.Settings.ViewUniqueId == "view-1" &&
            read.Settings.LinkUniqueIds.Single() == "link-1" && read.Settings.HostGroups.Single() == "pipes" &&
            read.Settings.LinkGroups.SequenceEqual(new[] { "walls", "floors" }), "Settings round trip");
        Check(read.Complete && read.FailedPairs == 2 && read.NoSolidElements == 3 && read.CheckedAt == result.CheckedAt &&
            read.Against.Count == 2 && read.Warnings.Single() == "предупреждение", "Result round trip");

        ModelClashSkipped skipped = read.Skipped.Single();
        Check(read.HasUncheckedList() && read.Unchecked() == 1501 && skipped.Reason == ModelClashSkipped.NoSolids &&
            skipped.Element.Id == 789 && skipped.Element.LinkUniqueId == "link-1" && skipped.Element.File == "АР" &&
            skipped.Element.Family == "Семейство" && skipped.Element.Type == "Тип" &&
            read.FailedList.Single().A.Id == 1 && read.FailedList.Single().B.LinkUniqueId == "link-1", "Unchecked list round trip");

        string oldPath = Path.Combine(folder, "old.json");
        File.WriteAllText(oldPath, "{\"Settings\":{\"Scope\":0},\"CheckedAt\":\"2026-12-22 10:00:00.000\"," +
            "\"FailedPairs\":2,\"NoSolidElements\":78,\"Clashes\":[]}");
        ModelClashResult old = ModelClashStore.Read(oldPath);
        Check(!old.HasUncheckedList() && old.Unchecked() == 80 && old.FailedList == null, "Result without the unchecked list");

        ClashReport report = ModelClashStore.ToReport(path, read);
        ClashItem item = report.Items[0];
        Check(report.Files.Single() == path && item.Source == path && item.FromModel && item.UnitToFeet == 1 &&
            item.Distance == "35 мм" && item.Point[1] == -2.25 && item.BoxMin[1] == -3 && item.BoxMax[2] == 4 &&
            item.Item1.Id == 123 && item.Item1.LinkUniqueId == "" && item.Item2.LinkUniqueId == "link-1", "Item round trip");

        void Mark(int index, ClashStatus status, string at, string comment)
        {
            ClashItem marked = report.Items[index];
            marked.Status = status; marked.ChangedAt = at; marked.Comment = comment;
            ClashStatusStore.Save(marked);
        }
        Mark(0, ClashStatus.Fixed, "2026-12-23 09:59:59.999", "исправил");
        Mark(1, ClashStatus.Fixed, "2026-12-23 10:00:00.001", "исправил во время проверки");
        Mark(2, ClashStatus.Fake, "2026-12-22 10:00:00.000", "гильза");
        string sidecar = File.ReadAllText(ClashStatusStore.SidecarOf(path));

        // Повторная проверка: другой порядок и номера, ключи прежние.
        read.Clashes.Reverse();
        for (int i = 0; i < read.Clashes.Count; i++) read.Clashes[i].Name = "Коллизия " + (i + 10);
        ModelClashStore.Save(path, read);
        var next = ModelClashStore.ToReport(path, ModelClashStore.Read(path)).Items.ToDictionary(i => i.Key);
        Check(next["old"].Status == ClashStatus.New && next["old"].Comment == "исправил" &&
            next["old"].Description == ModelClashStore.FoundAgain, "Fixed clash found again must be reopened");
        Check(next["new"].Status == ClashStatus.Fixed && next["new"].Description == "", "Status set after the check start was reset");
        Check(next["fake"].Status == ClashStatus.Fake && next["fake"].Comment == "гильза", "Fake status lost after recheck");
        Check(File.ReadAllText(ClashStatusStore.SidecarOf(path)) == sidecar, "Loading rewrote the status file");

        File.WriteAllText(path, "{\"Settings\":");
        bool damaged = false;
        try { ModelClashStore.Read(path); }
        catch (InvalidDataException) { damaged = true; }
        Check(damaged, "Damaged result read as empty");
        Console.WriteLine("PASS: model clash pair keys, result and settings persistence, unchecked list, old results, statuses and reopening of fixed clashes");
    }
}
