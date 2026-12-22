using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace PluginForRevit2022.Core
{
    /// <summary>Носитель SM_ID: элемент проекта или связи. <see cref="IsOwner"/> — на элементе записан его же UniqueId.</summary>
    internal sealed class SmIdCarrier
    {
        public string Key;
        public string Id;
        public bool IsOwner;
        public bool IsLinked;
    }

    /// <summary>Разбор повторяющегося ID: кто оставляет номер, кто получает новый.</summary>
    internal sealed class SmIdDuplicate
    {
        public string Id;
        /// <summary>null — оригинал не определить: ничего не менять, показать человеку.</summary>
        public SmIdCarrier Owner;
        public List<SmIdCarrier> Carriers = new List<SmIdCarrier>();
        public IEnumerable<SmIdCarrier> Copies => Owner == null ? Enumerable.Empty<SmIdCarrier>() : Carriers.Where(c => c != Owner);
    }

    /// <summary>Формат «ОБЪЕКТ_ТИП_НОМЕР», номера и повторы. Без Revit API: проверяется тестами вне Revit.</summary>
    internal static class SmIdRules
    {
        public const string Level = "LEVEL";
        public const string Room = "ROOM";
        public const string Door = "DOOR";
        public const string Turnstile = "TURNSTILE";
        public const string Wicket = "WICKET";

        public static readonly string[] Keys =
        {
            Level, Room, Door, "READER", "CTRL", "CABINET", "TERMINAL", "CAMERA", "FIREDET", "MOTION", "CONTACT", "SENSOR", Turnstile, Wicket, "EXITBTN", "RELEASE", "FIREBTN", "PANIC", "LOCK", "KEYBOX", "KIOSK",
        };

        private static readonly Regex IdPattern = new Regex(@"^([A-Z0-9]+)_([A-Z]+)_([0-9]{4,})\z", RegexOptions.CultureInvariant);
        private static readonly Regex ObjectPattern = new Regex(@"^[A-Z0-9]+\z", RegexOptions.CultureInvariant);

        public static bool IsObjectCode(string code) => !string.IsNullOrEmpty(code) && ObjectPattern.IsMatch(code);

        public static bool IsKey(string key) => key != null && Keys.Contains(key, StringComparer.Ordinal);

        /// <summary>
        /// Ключи, доступные категории (имя BuiltInCategory). Двери — DOOR или WICKET; турникет и калитка —
        /// только в своих категориях; остальным категориям доступны прочие ключи.
        /// </summary>
        public static string[] KeysFor(string category)
        {
            if (category == "OST_Doors") return new[] { Door, Wicket };
            bool gate = category == "OST_SpecialityEquipment" || category == "OST_GenericModel";
            bool turnstile = gate || category == "OST_SecurityDevices";
            return Keys.Where(k => (k != Turnstile || turnstile) && (k != Wicket || gate)).ToArray();
        }

        public static string Format(string objectCode, string key, long number)
        {
            if (!IsObjectCode(objectCode)) throw new ArgumentException($"Код объекта «{objectCode}»: только латинские заглавные буквы и цифры.");
            if (!IsKey(key)) throw new ArgumentException($"Неизвестный ключ «{key}». Ключи: {string.Join(", ", Keys)}.");
            if (number < 1) throw new ArgumentOutOfRangeException(nameof(number), "Номер должен быть положительным.");
            return objectCode + "_" + key + "_" + number.ToString("D4", CultureInfo.InvariantCulture);
        }

        public static bool TryParse(string id, out string objectCode, out string key, out long number)
        {
            objectCode = null;
            key = null;
            number = 0;
            Match match = id == null ? Match.Empty : IdPattern.Match(id);
            if (!match.Success || !long.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out number)) return false;
            objectCode = match.Groups[1].Value;
            key = match.Groups[2].Value;
            return true;
        }

        public static string CounterKey(string objectCode, string key) => objectCode + "_" + key;

        /// <summary>Наибольшие найденные номера по «ОБЪЕКТ_ТИП».</summary>
        public static Dictionary<string, long> MaxNumbers(IEnumerable<string> ids)
        {
            var result = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (string id in ids)
            {
                if (!TryParse(id, out string objectCode, out string key, out long number)) continue;
                string counter = CounterKey(objectCode, key);
                if (!result.TryGetValue(counter, out long max) || number > max) result[counter] = number;
            }
            return result;
        }

        /// <summary>Следующий номер: после счётчика и найденных, но не меньше начального.</summary>
        public static long NextNumber(long counter, long found, long start) =>
            Math.Max(Math.Max(counter, found) + 1, Math.Max(start, 1));

        /// <summary>
        /// Повторы среди носителей. Оригинал — единственный носитель, на котором записан его UniqueId.
        /// Если таких нет или несколько, оригинал не определён. Единственный носитель ID повтором не является.
        /// </summary>
        public static List<SmIdDuplicate> Duplicates(IEnumerable<SmIdCarrier> carriers)
        {
            var result = new List<SmIdDuplicate>();
            foreach (var group in carriers.Where(c => !string.IsNullOrEmpty(c.Id)).GroupBy(c => c.Id, StringComparer.Ordinal))
            {
                List<SmIdCarrier> list = group.ToList();
                if (list.Count < 2) continue;
                List<SmIdCarrier> owners = list.Where(c => c.IsOwner).Take(2).ToList();
                result.Add(new SmIdDuplicate { Id = group.Key, Owner = owners.Count == 1 ? owners[0] : null, Carriers = list });
            }
            return result;
        }

        /// <summary>Номера списком диапазонов: «OBJ_DOOR_0001…0004, OBJ_DOOR_0007».</summary>
        public static string Ranges(IEnumerable<string> ids)
        {
            var parsed = new List<(string prefix, long number, string id)>();
            foreach (string id in ids)
                if (TryParse(id, out string objectCode, out string key, out long number))
                    parsed.Add((CounterKey(objectCode, key), number, id));
            var parts = new List<string>();
            foreach (var group in parsed.GroupBy(p => p.prefix, StringComparer.Ordinal))
            {
                var sorted = group.OrderBy(p => p.number).ToList();
                for (int i = 0; i < sorted.Count;)
                {
                    int j = i;
                    while (j + 1 < sorted.Count && sorted[j + 1].number == sorted[j].number + 1) j++;
                    parts.Add(i == j ? sorted[i].id : sorted[i].id + "…" + sorted[j].number.ToString("D4", CultureInfo.InvariantCulture));
                    i = j + 1;
                }
            }
            return string.Join(", ", parts);
        }

        /// <summary>CSV для Excel: разделитель «;», кавычки удваиваются, формулы не исполняются.</summary>
        public static string Csv(IEnumerable<string[]> rows)
        {
            var text = new StringBuilder();
            foreach (string[] row in rows) text.Append(string.Join(";", row.Select(Cell))).Append("\r\n");
            return text.ToString();
        }

        private static string Cell(string value)
        {
            value = value ?? "";
            if (value.Length > 0 && "=+-@\t".IndexOf(value[0]) >= 0) value = "'" + value;
            return value.IndexOfAny(new[] { ';', '"', '\r', '\n' }) < 0 ? value : "\"" + value.Replace("\"", "\"\"") + "\"";
        }
    }
}
