using System;
using System.Collections.Generic;
using System.Linq;
using PluginForRevit2022.Core;

internal static class Smoke
{
    private static int _failed, _passed;

    private static void Check(bool condition, string name)
    {
        if (condition) _passed++;
        else { _failed++; Console.WriteLine("FAIL: " + name); }
    }

    private static int Main()
    {
        Check(SmIdRules.Format("OBJ1TEST", "DOOR", 7) == "OBJ1TEST_DOOR_0007", "формат");
        Check(SmIdRules.Format("OBJ1TEST", "DOOR", 12345) == "OBJ1TEST_DOOR_12345", "номер больше 9999");
        Check(SmIdRules.TryParse("OBJ1TEST_DOOR_12345", out string obj, out string key, out long n) && obj == "OBJ1TEST" && key == "DOOR" && n == 12345, "разбор");
        foreach (string bad in new[] { "OBJ_DOOR_007", "obj_DOOR_0001", "OBJ_DOOR_0001 ", "OBJ_DOOR_0001\n", "OBJ_DOOR", "OB J_DOOR_0001", "", null })
            Check(!SmIdRules.TryParse(bad, out _, out _, out _), "неверный формат «" + bad + "»");
        Check(!SmIdRules.IsObjectCode("ОБЪ") && !SmIdRules.IsObjectCode("A_B") && !SmIdRules.IsObjectCode("A\n"), "код объекта");
        Check(!SmIdRules.IsKey("ZONE") && !SmIdRules.IsKey("CEILING") && SmIdRules.IsKey("SENSOR"), "ключи");

        // Турникет и калитка.
        Check(SmIdRules.Format("A", "TURNSTILE", 1) == "A_TURNSTILE_0001" && SmIdRules.TryParse("A_WICKET_0002", out _, out string gate, out _) && gate == "WICKET", "турникет и калитка: формат");
        Check(SmIdRules.KeysFor("OST_Doors").SequenceEqual(new[] { "DOOR", "WICKET" }), "двери: DOOR (по умолчанию) или WICKET");
        foreach (string category in new[] { "OST_SpecialityEquipment", "OST_GenericModel" })
            Check(SmIdRules.KeysFor(category).Contains("TURNSTILE") && SmIdRules.KeysFor(category).Contains("WICKET"), category);
        Check(SmIdRules.KeysFor("OST_SecurityDevices").Contains("TURNSTILE") && !SmIdRules.KeysFor("OST_SecurityDevices").Contains("WICKET"), "охранные устройства");
        Check(!SmIdRules.KeysFor("OST_DataDevices").Contains("TURNSTILE") && !SmIdRules.KeysFor("OST_DataDevices").Contains("WICKET") &&
              SmIdRules.KeysFor("OST_DataDevices").Contains("READER"), "прочие категории");

        foreach (string button in new[] { "EXITBTN", "RELEASE", "FIREBTN", "PANIC" })
            Check(SmIdRules.KeysFor("OST_FireAlarmDevices").Contains(button) && !SmIdRules.KeysFor("OST_Doors").Contains(button) &&
                  SmIdRules.TryParse(SmIdRules.Format("A", button, 1), out _, out string parsed, out _) && parsed == button, "кнопка " + button);
        Check(!SmIdRules.IsKey("BUTTON"), "общего ключа кнопок нет");

        Check(SmIdRules.KeysFor("OST_SecurityDevices").Contains("LOCK") && !SmIdRules.KeysFor("OST_Doors").Contains("LOCK") &&
              SmIdRules.Format("A", "LOCK", 1) == "A_LOCK_0001", "замок");

        foreach (string added in new[] { "KEYBOX", "KIOSK" })
            Check(SmIdRules.KeysFor("OST_SecurityDevices").Contains(added) && !SmIdRules.KeysFor("OST_Doors").Contains(added) &&
                  SmIdRules.TryParse(SmIdRules.Format("A", added, 1), out _, out string read, out _) && read == added, "ключ " + added);

        // Пропуски: номер удалённого не выдаётся повторно; чужой код объекта и чужой ключ не считаются.
        var max = SmIdRules.MaxNumbers(new[] { "A_DOOR_0001", "A_DOOR_0005", "B_DOOR_0900", "A_ROOM_0100", "мусор", null });
        Check(max["A_DOOR"] == 5 && max["B_DOOR"] == 900 && max["A_ROOM"] == 100, "максимумы");
        Check(SmIdRules.NextNumber(0, max["A_DOOR"], 1) == 6, "пропуски");
        Check(SmIdRules.NextNumber(9, 5, 1) == 10, "счётчик после удаления");
        Check(SmIdRules.NextNumber(0, 0, 100) == 100 && SmIdRules.NextNumber(150, 0, 100) == 151, "начальный номер");
        Check(SmIdRules.NextNumber(9999, 0, 1) == 10000, "после 9999");

        SmIdCarrier Carrier(string element, string id, bool owner, bool linked = false) =>
            new SmIdCarrier { Key = element, Id = id, IsOwner = owner, IsLinked = linked };

        var duplicates = SmIdRules.Duplicates(new[]
        {
            Carrier("original", "A_DOOR_0001", true), Carrier("copy", "A_DOOR_0001", false),
            Carrier("x", "A_DOOR_0002", false), Carrier("y", "A_DOOR_0002", false),
            Carrier("p", "A_DOOR_0003", true), Carrier("q", "A_DOOR_0003", true),
            Carrier("single", "A_DOOR_0004", false), Carrier("empty1", "", false), Carrier("empty2", "", false),
            Carrier("linked", "A_DOOR_0005", true, true), Carrier("pasted", "A_DOOR_0005", false),
        }).ToDictionary(d => d.Id);
        Check(duplicates.Count == 4, "только повторы");
        Check(duplicates["A_DOOR_0001"].Owner.Key == "original" && duplicates["A_DOOR_0001"].Copies.Single().Key == "copy", "копия");
        Check(duplicates["A_DOOR_0002"].Owner == null && !duplicates["A_DOOR_0002"].Copies.Any(), "оригинал не определён");
        Check(duplicates["A_DOOR_0003"].Owner == null, "два владельца");
        Check(duplicates["A_DOOR_0005"].Owner.IsLinked && duplicates["A_DOOR_0005"].Copies.Single().Key == "pasted", "оригинал в связи");

        Check(SmIdRules.Ranges(new[] { "A_DOOR_0002", "A_DOOR_0001", "A_DOOR_0003", "A_DOOR_0007" }) == "A_DOOR_0001…0003, A_DOOR_0007", "диапазоны");
        Check(SmIdRules.Csv(new[] { new[] { "a;b", "c\"d", "=1+1", null } }) == "\"a;b\";\"c\"\"d\";'=1+1;\r\n", "CSV");

        Console.WriteLine($"SmId: пройдено {_passed}, ошибок {_failed}.");
        return _failed == 0 ? 0 : 1;
    }
}
