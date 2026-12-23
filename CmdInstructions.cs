using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using AerBIM.Manager.Core;
using Grid = System.Windows.Controls.Grid;
using TextBox = System.Windows.Controls.TextBox;

namespace AerBIM.Manager
{
    internal enum InstructionKind { Heading, SubHeading, Text, Step, Dash, Check, Bullet, Table }

    /// <summary>Один элемент инструкции: абзац, шаг или таблица.</summary>
    internal sealed class InstructionBlock
    {
        public InstructionKind Kind;
        public string Text;
        public double[] Widths;
        /// <summary>Строки таблицы, первая — заголовок.</summary>
        public string[][] Rows;
    }

    /// <summary>
    /// Инструкции «что сделать по порядку» — своя для каждой системы, окна самодостаточны.
    /// Названия кнопок и полей сверены с интерфейсом, проверки — с маркировкой и Core/CableJournal.
    /// </summary>
    internal static class JournalInstructions
    {
        private static readonly Dictionary<string, Window> OpenWindows = new Dictionary<string, Window>();
        private const string Template = @"C:\Program Files\AerBIM\AerBIM Manager\Шаблоны\templ_kzh.xlsx";
        private const string Floor = "Параметр этажа из «Настроек маркировки»";
        private const string Intro = "Выполняйте карты по порядку. Каждый шаг содержит одно действие. Строка «Контроль» показывает, что должно получиться. Если не получилось, дальше не идите, откройте раздел «Неисправности».";

        private static InstructionBlock Block(InstructionKind kind, string text) => new InstructionBlock { Kind = kind, Text = text };
        private static InstructionBlock H(string text) => Block(InstructionKind.Heading, text);
        private static InstructionBlock Sub(string text) => Block(InstructionKind.SubHeading, text);
        private static InstructionBlock T(string text) => Block(InstructionKind.Text, text);
        private static InstructionBlock S(string text) => Block(InstructionKind.Step, text);
        private static InstructionBlock D(string text) => Block(InstructionKind.Dash, text);
        private static InstructionBlock C(string text) => Block(InstructionKind.Check, text);
        private static InstructionBlock B(string text) => Block(InstructionKind.Bullet, text);
        private static InstructionBlock Table(double[] widths, IEnumerable<string[]> rows) =>
            new InstructionBlock { Kind = InstructionKind.Table, Widths = widths, Rows = rows.ToArray() };
        private static string[] Row(params string[] cells) => cells;

        public static IReadOnlyList<InstructionBlock> Aps => Build("aps");
        public static IReadOnlyList<InstructionBlock> Security => Build("security");
        public static IReadOnlyList<InstructionBlock> Souye => Build("souye");

        public static IReadOnlyList<InstructionBlock> Clashes => new[]
        {
            H("1. Отчёт Navisworks"),
            B("В Clash Detective выгрузите отчёт в HTML (табличный) или XML. Подходят и точки обзора в XML."),
            B("Панель «Коллизии» → «Navisworks» → «Открыть отчёт…». Можно выбрать несколько файлов сразу."),
            H("2. Работа с коллизиями"),
            B("Флажок «Только модель «…»» оставляет коллизии, в которых участвует элемент открытой модели; при переключении на другую модель список перестраивается."),
            B("Кнопки ◀ ▶ или стрелки — переход по коллизиям. Коллизия показывается на 3D-виде «AerBIM — Коллизии» секущим кубом 3×3×3 м, элементы проекта выделяются."),
            B("Статус: «В работе», «Передано смежному разделу», «Фиктивная» (укажите в комментарии почему), «Исправлено». Автор — имя пользователя Revit."),
            B("Статусы и комментарии хранятся в файле рядом с отчётом: коллеги видят их, открыв тот же отчёт. Скриншоты сохраняются в соседней папке .aerbim.json.images; передавайте её вместе с отчётом и JSON."),
            H("3. Лотки соединили и разделили — ID сменился"),
            B("Пока Revit открыт с плагином, он записывает замены ID лотков, коробов и их соединительных деталей при соединении и разделении."),
            B("Окно коллизий находит элемент по новому ID и пишет об этом в строке состояния. Если в журнале замены нет — ищет элемент того же файла и категории у точки коллизии (50 мм)."),
            B("Журнал хранится на этом компьютере: %AppData%\\AerBIM\\idmap."),
            H("4. Excel"),
            B("«Выгрузить в Excel…»: лист «Коллизии» — все, кроме исправленных; «Исправлено» — исправленные; «Сводка» — счёт по проверкам и статусам."),
            B("С флажком «Только модель «…»» в файл попадают только коллизии этой модели."),
            B("Столбцы «новый ID» — ID элемента после соединения/разделения лотков."),
            B("Скопируйте скриншот (Win+Shift+S), выберите коллизию и нажмите «Вставить скрин из буфера» или Ctrl+V вне комментария. Повторная вставка заменяет скрин, «Убрать скрин» возвращает картинку Navisworks."),
            B("Скриншот встраивается в столбец «Скриншот» на листах «Коллизии» и «Исправлено»: файл Excel можно передавать отдельно от картинок."),
            H("5. Коллизии в модели"),
            B("Панель «Коллизии» → «В модели» → «Новая проверка…». Выберите область, с чем проверять (сама модель и загруженные связи), категории и допуск."),
            B("Проверка идёт порциями: Revit и окно доступны. «Остановить» или закрытие окна сохраняют найденное как неполный результат."),
            B("Не считаются коллизией: соединённые участки и фитинги, изоляция на своём элементе, семейство и его основа, панели и импосты одного витража, соединённая геометрия, трассы КЖ, снесённые элементы и неосновные варианты."),
            B("Над списком — сколько пар и элементов проверить не удалось: для них отсутствие коллизии не подтверждено."),
            B("Статусы и комментарии сохраняются при повторной проверке. «Исправлено», найденное снова, возвращается в «Не рассмотрено»."),
            B("Результат и отметки лежат в профиле пользователя (%AppData%\\AerBIM\\clashes\\model): коллеги их не видят, передавайте выгрузку Excel."),
        };

        private static IReadOnlyList<InstructionBlock> Build(string system)
        {
            var list = new List<InstructionBlock> { T(Intro) };
            list.AddRange(Summary(system));
            list.AddRange(Preparation(system));
            list.AddRange(system == "aps" ? ApsMap() : system == "souye" ? SouyeMap() : SecurityMap());
            list.AddRange(Changes(system));
            list.AddRange(Troubles(system));
            list.AddRange(Details(system));
            return list;
        }

        private static IEnumerable<InstructionBlock> Summary(string system)
        {
            bool aps = system == "aps", souye = system == "souye", security = system == "security";
            var rows = new List<string[]>
            {
                Row("Параметр", "Где", "Для чего", "Кто заполняет"),
                Row("Комментарии", "Приборы, устройства, трассы, переходы", "Относит элемент к системе, например " + (aps ? "АПС" : souye ? "СОУЭ" : "СОТС"), "Вы"),
                Row(Floor, "Трассы", "Связывает трассу с устройствами этажа. Только число", "Вы"),
                Row(Floor, "Приборы и устройства", "Этаж в марке и журнале", "Маркировка, по уровню"),
                Row("ADSK_Группирование или О_Группирование", "Трассы", "Относит трассу к прибору и линии. Нужен для порядка по трассам", "Вы"),
            };
            if (aps) rows.Add(Row("ARBM_ПСБ_БЦО", "Приборы", "Код прибора, для АПС это ARK", "Вы"));
            rows.Add(Row("ARBM_ПСБ_БЦО", "Устройства", "Код типа устройства, например " + (souye ? "BIAL" : "BTH"), "Маркировка, из «Настроек маркировки»"));
            if (aps) rows.Add(Row("ARBM_SP_ElementMark", "Приборы", "Номер прибора", "Вы"));
            rows.Add(Row("ARBM_SP_ElementMark", "Устройства", aps ? "Номер или адрес на линии" : "Номер на линии", "Маркировка"));
            if (aps) rows.Add(Row("ARBM_SP_AddressCount", "Устройства", "Сколько адресов занимает устройство. Пусто означает один", "Вы"));
            if (!security)
            {
                rows.Add(Row("ARBM_Корпус", "Приборы и устройства", "Корпус " + (souye ? "или зона " : "") + "в марке", "Маркировка, из окна «Маркировка»"));
                rows.Add(Row("ARBM_Номер прибора, ARBM_Номер линии", "Устройства", "К какой линии относится устройство", "Маркировка"));
            }
            if (souye) rows.Add(Row("ARBM_Номер прибора", "Стойка", "Список приборов в стойке, например 1,2,3", "Вы"));
            if (security) rows.Add(Row("ARBM_ПСБ_Адрес устройства", "Устройства", "Прибор и шлейф, например 1.2", "Маркировка"));
            rows.Add(Row("ARBM_ПС_Имя изделия", souye ? "Стойка" : "Приборы", "Имя прибора, по нему журнал его находит", "Маркировка, когда вы кликнете прибор"));
            if (souye) rows.Add(Row("ADSK_Номинальная мощность", "Оповещатели", "Расчёт сечения кабеля. Больше нуля", "Вы"));

            yield return H("Сводка параметров");
            yield return T("Вручную заполняется только то, где в столбце «Кто заполняет» написано «Вы».");
            yield return Table(new[] { 1.4, 1.0, 1.7, 1.0 }, rows);
        }

        private static IEnumerable<InstructionBlock> Preparation(string system)
        {
            yield return H("Карта 1. Подготовка проекта");
            yield return T("Выполняется один раз на проект.");

            yield return Sub("1.1. Добавить параметры");
            yield return S("Откройте проект.");
            yield return S("Нажмите «Параметры из ФОП».");
            yield return S("Нажмите «ФОП плагина».");
            yield return S("Отметьте параметры из сводки. Под параметром видно, есть ли он уже в модели.");
            yield return S("Проверьте категории. Каждый отмеченный параметр получит все отмеченные категории.");
            yield return S("Выберите «Экземпляр».");
            yield return S("Нажмите «Предпросмотр».");
            yield return S("Прочитайте результат.");
            yield return S("Нажмите «Добавить».");
            yield return T("Этот пункт можно пропустить: перед маркировкой и журналом плагин сам проверит параметры и предложит добавить недостающие (пункт 1.4).");
            yield return C("в результате нет группы «Не добавлено».");

            yield return Sub("1.2. Заполнить «Комментарии»");
            yield return S("Нажмите «Комментарии по наборам».");
            yield return S("Впишите значение каждому нужному рабочему набору, например " + (system == "aps" ? "АПС." : system == "souye" ? "СОУЭ." : "СОТС."));
            yield return S("Нажмите «Записать».");
            yield return S("Прочитайте предпросмотр.");
            yield return S("Нажмите «Да».");
            yield return T("Если рабочих наборов нет, заполните «Комментарии» вручную.");
            yield return C("у прибора, устройств, трасс и переходов одной системы «Комментарии» одинаковые.");

            yield return Sub("1.3. Настроить маркировку");
            yield return S("Нажмите «Настройки маркировки».");
            yield return S("Поставьте галочку " + (system == "aps" ? "«АПС»" : system == "souye" ? "«СОУЭ»" : "«СОТС»") + " у семейств, которые входят в линию.");
            yield return S("Впишите БЦО каждому такому семейству, например " + (system == "souye" ? "BIAL." : "BTH."));
            yield return S("Раскройте «Параметры КЖ и СОУЭ».");
            yield return S("Выберите «Параметр этажа». Нужен общий параметр экземпляра, например ADSK_Этаж.");
            yield return S("Задайте «Запас кабеля, %» своей системы.");
            yield return S("Задайте «Запас на каждую линию, м».");
            if (system == "souye") yield return S("В поле «Использование корпуса в СОУЭ» выберите «Разные корпуса» или «Функциональные зоны».");
            yield return S("Нажмите «Сохранить».");
            yield return T("Чтобы правила были у всех коллег:");
            yield return S("Откройте «Профили…».");
            yield return S("Выберите «Сохранить правила в модель…».");
            yield return C("у каждого семейства с галочкой заполнен БЦО.");

            yield return Sub("1.4. Окно проверки");
            yield return T("Окно открывается само перед маркировкой и журналом, если чего-то не хватает. Если всё на месте, окна не будет.");
            yield return S("Посмотрите столбец «Состояние»:");
            yield return D("«Блокирует»: продолжить нельзя, исправьте по столбцу «Что сделать»;");
            yield return D("«Не хватает»: плагин добавит параметр сам;");
            yield return D("«Исправить вручную»: плагин не может исправить это сам;");
            yield return D("«Желательно»: команда сработает и без этого.");
            yield return S("Нажмите «Добавить недостающее».");
            yield return S("Если окно не закрылось, прочитайте оставшиеся строки.");
            yield return S("Нажмите «Продолжить без изменений», только если понимаете, чего будет не хватать.");
            yield return C("окно закрылось и команда продолжилась.");
        }

        /// <summary>Подготовка трасс: общие шаги, между этажом и стыками — группирование своей системы.</summary>
        private static IEnumerable<InstructionBlock> Routes(string number, string comment, params InstructionBlock[] grouping)
        {
            yield return Sub(number + ". Подготовить трассы");
            yield return S("Выделите трассы одной линии.");
            yield return S($"В «Комментарии» впишите значение системы, например {comment}.");
            yield return S("В параметр этажа впишите число: этаж, на котором стоят устройства этой трассы. Кабель под перекрытием 4 этажа над устройствами 3 этажа получает 3.");
            foreach (InstructionBlock block in grouping) yield return block;
            yield return S("Состыкуйте концы трасс. Зазор до 3 мм.");
            yield return S("Доведите трассу до прибора и каждого устройства. Расстояние в плане до 300 мм.");
            yield return S("Если линия идёт на другой этаж, поставьте «ARBM_Межэтажный переход» на каждом этаже в одной точке плана.");
            yield return S("Заполните у переходов те же «Комментарии».");
            yield return S("Доведите трассу до перехода. Для порядка по трассам — вплотную, до 100 мм. Журналу достаточно 300 мм.");
            yield return C("у всех трасс линии заполнены «Комментарии», этаж и группирование.");
        }

        /// <summary>От клика по прибору до записи — одинаково для всех систем.</summary>
        private static IEnumerable<InstructionBlock> Selection()
        {
            yield return S("Выберите устройства:");
            yield return D("порядок «Вручную» — кликами или рамкой на виде;");
            yield return D("порядок «По трассам» — кнопками «Выбрать рамкой» или «Выбрать кликами», Esc заканчивает выбор.");
            yield return S("При порядке «Вручную» раскройте «Устройства и порядок» и проверьте номера.");
            yield return S("Завершите набор:");
            yield return D("«Вручную» — «Промаркировать выбранное»;");
            yield return D("«По трассам» — «К предпросмотру».");
            yield return S("Если открылось окно подтверждения, прочитайте его. Исключённые устройства и предупреждения разберите до записи.");
            yield return S("Подтвердите запись.");
        }

        private static IEnumerable<InstructionBlock> MarkingStart(string system)
        {
            yield return S("Нажмите «Маркировка».");
            yield return S($"В поле «Система» выберите {system}.");
            yield return S("В поле «Порядок номеров» выберите:");
            yield return D("«Автоматически по трассам журнала», если трассы нарисованы (далее «По трассам»);");
            yield return D("«Вручную, выбором устройств», если порядок задаёте вы (далее «Вручную»).");
        }

        private static IEnumerable<InstructionBlock> JournalSave()
        {
            yield return S("Выберите форму:");
            yield return D("«Текущая форма AerBIM — выбрать шаблон Excel»;");
            yield return D("«Форма А3 — встроенный шаблон по образцу СПС.КЖ».");
            yield return S("Для формы AerBIM выберите шаблон " + Template + ".");
        }

        private static IEnumerable<InstructionBlock> ApsMap()
        {
            yield return H("Карта 2. АПС");
            yield return T("До начала: карта 1 выполнена.");

            yield return Sub("2.1. Подготовить прибор");
            yield return S("Выделите прибор (категория «Электрооборудование»).");
            yield return S("В «ARBM_ПСБ_БЦО» впишите ARK.");
            yield return S("В «ARBM_SP_ElementMark» впишите номер прибора: 1, 2, 3.");
            yield return S("Повторите для остальных приборов. Номера в одном корпусе не повторяются.");

            foreach (InstructionBlock block in Routes("2.2", "АПС",
                S("В «ADSK_Группирование» впишите СПС_АЛС.прибор.линия, например СПС_АЛС.3.1."))) yield return block;

            yield return Sub("2.3. Разметить линию");
            yield return S("Заполните у устройств линии те же «Комментарии».");
            yield return S("Если устройство занимает несколько адресов, впишите их число в «ARBM_SP_AddressCount».");
            foreach (InstructionBlock block in MarkingStart("АПС")) yield return block;
            yield return S("Введите «Корпус».");
            yield return S("Введите «Номер прибора».");
            yield return S($"Введите «Номер линии (1–{DeviceMarkingOperations.MaxApsLine})».");
            yield return S("Введите «Комментарии».");
            yield return S("Задайте «Начать нумерацию с».");
            yield return S("Нажмите «Далее: выбрать устройства».");
            yield return S("Кликните прибор.");
            foreach (InstructionBlock block in Selection()) yield return block;
            yield return C($"плагин сообщил, сколько устройств размечено. Последний адрес линии не больше {DeviceMarkingOperations.LineCapacity}.");

            yield return Sub("2.4. Сделать журнал");
            yield return S("На панели «Кабельный журнал» откройте список кнопки.");
            yield return S("Выберите «Журнал АПС».");
            yield return S("Кликните элемент с нужными «Комментариями», например прибор.");
            yield return S("Если плагин показал шлейфы для проверки порядка, проверьте их.");
            yield return S("В том же окне нажмите «Сформировать КЖ».");
            foreach (InstructionBlock block in JournalSave()) yield return block;
            yield return S("Укажите, куда сохранить файл.");
            yield return S("Откройте файл и проверьте все жёлтые длины по трассам.");
            yield return C("в журнале есть все линии, жёлтые длины проверены.");
        }

        private static IEnumerable<InstructionBlock> SecurityMap()
        {
            yield return H("Карта 2. СОТС");
            yield return T("До начала: карта 1 выполнена.");

            yield return Sub("2.1. Подготовить прибор");
            yield return S("Дайте каждому прибору свой номер. Номер не повторяется во всём здании, даже на разных этажах.");
            yield return T("Имя «ARBM_ПС_Имя изделия» можно не заполнять: плагин запишет его при маркировке в виде ARK.этаж.номер, например ARK.3.1.");

            foreach (InstructionBlock block in Routes("2.2", "СОТС",
                S("В «ADSK_Группирование» впишите значение, которое заканчивается на АЛС.прибор.шлейф, например АЛС.1.2."))) yield return block;

            yield return Sub("2.3. Разметить шлейф");
            yield return S("Заполните у устройств шлейфа те же «Комментарии».");
            foreach (InstructionBlock block in MarkingStart("СОТС")) yield return block;
            yield return S("Введите «Номер прибора».");
            yield return S("Введите «Номер линии» — это номер шлейфа.");
            yield return S("Введите «Комментарии». С пустым полем плагин не отбирает устройства по системе.");
            yield return S("Задайте «Начать нумерацию с».");
            yield return S("Нажмите «Далее: выбрать устройства».");
            yield return S("Кликните прибор.");
            foreach (InstructionBlock block in Selection()) yield return block;
            yield return C("у извещателя «ARBM_ПСБ_Адрес устройства» имеет вид 1.2, в «ARBM_SP_ElementMark» стоит номер.");

            yield return Sub("2.4. Сделать журнал");
            yield return S("На панели «Кабельный журнал» откройте список кнопки.");
            yield return S("Выберите журнал:");
            yield return D("«Журнал СОТС все» — все приборы;");
            yield return D("«Журнал СОТС по «Комментариям»» — одна система.");
            yield return S("Для журнала по «Комментариям» кликните элемент этой системы.");
            foreach (InstructionBlock block in JournalSave()) yield return block;
            yield return S("Укажите, куда сохранить файл.");
            yield return S("Откройте файл и проверьте жёлтые длины.");
            yield return C("в журнале есть все шлейфы, жёлтые длины проверены.");
        }

        private static IEnumerable<InstructionBlock> SouyeMap()
        {
            yield return H("Карта 2. СОУЭ");
            yield return T("До начала: карта 1 выполнена, в ней выбран режим «Разные корпуса» или «Функциональные зоны».");

            yield return Sub("2.1. Подготовить стойку и оповещатели");
            yield return S("В «ARBM_Номер прибора» стойки перечислите приборы через запятую: 1,2,3.");
            yield return S("У каждого оповещателя заполните «ADSK_Номинальная мощность», больше нуля.");
            yield return S("В режиме «Разные корпуса» проверьте, что корпус стойки и оповещателей одинаков.");

            foreach (InstructionBlock block in Routes("2.2", "СОУЭ",
                S("Заполните «ADSK_Группирование»:"),
                D("ЛРО.2.1 — участок прибора 2, линии 1;"),
                D("ЛРО.2 — общий участок всех линий прибора 2;"),
                D("ЛРО.1, ЛРО.2 — общий участок двух приборов."),
                T("Для СОУЭ этаж обязателен у всех трасс линии."))) yield return block;

            yield return Sub("2.3. Разметить линию");
            yield return S("Заполните у оповещателей линии те же «Комментарии».");
            foreach (InstructionBlock block in MarkingStart("СОУЭ")) yield return block;
            yield return S("Введите «Корпус». В режиме зон поле называется «Функциональная зона (необязательно)».");
            yield return S("Введите «Номер прибора в стойке».");
            yield return S($"Введите «Номер линии (1–{SouyeLineIdentity.MaxLine})».");
            yield return S("Введите «Комментарии».");
            yield return S("Задайте «Начать нумерацию с».");
            yield return S("Нажмите «Далее: выбрать устройства».");
            yield return S("Кликните стойку.");
            yield return S("Если в стойке несколько приборов, выберите нужный номер и нажмите «Выбрать».");
            foreach (InstructionBlock block in Selection()) yield return block;
            yield return C("марка имеет вид M2.BIAL.2.1.7: корпус, БЦО, прибор, линия, номер.");

            yield return Sub("2.4. Сделать журнал");
            yield return S("На панели «Кабельный журнал» откройте список кнопки.");
            yield return S("Выберите «Журнал СОУЭ».");
            yield return S("Кликните:");
            yield return D("стойку — в журнал попадут все её приборы;");
            yield return D("размеченный оповещатель — попадёт один прибор.");
            yield return S("Нажмите «Продолжить со стандартом ADSK».");
            foreach (InstructionBlock block in JournalSave()) yield return block;
            yield return S("Укажите, куда сохранить файл.");
            yield return S("Откройте файл.");
            yield return S("Проверьте жёлтые длины.");
            yield return S("Проверьте строки, где требуемое сечение больше каталога.");
            yield return C("в журнале есть все линии, предупреждения разобраны.");
        }

        private static IEnumerable<InstructionBlock> Changes(string system)
        {
            var rows = new List<string[]>
            {
                Row("Что нужно", "Что сделать"),
                Row("Продолжить линию в конец", "Выделите её устройство, нажмите «Маркировка», добавьте новые устройства, нажмите «Применить»"),
                Row("Вставить устройство в середину", "Нажмите «Добавить устройство», укажите линию и место. Следующие номера сдвинутся"),
                Row("Убрать устройство", "Нажмите «Удалить устройство». Пропуск в номерах закроется. «Комментарии» снимутся, этаж и ЗКПС останутся"),
                Row("Снять маркировку всей линии", "«Диспетчер линий», выберите строку, «Удалить линию». Устройства останутся в модели"),
            };
            if (system == "aps")
                rows.Add(Row("Изменить линию без перенумерации", "«Диспетчер линий», «Действия с АПС…», «Добавить без перенумерации…» или «Исключить без перенумерации…»"));

            yield return H("Карта 3. Изменить готовую линию");
            yield return Table(new[] { 1.0, 2.4 }, rows);
            yield return T("После любого изменения сделайте журнал заново.");
        }

        private static IEnumerable<InstructionBlock> Troubles(string system)
        {
            var rows = new List<string[]>
            {
                Row("Признак", "Причина", "Что сделать"),
                Row("Устройство нельзя выбрать кликом", "У семейства нет галочки системы", "Пункт 1.3"),
                Row("«Не задано БЦО»", "У семейства пустое БЦО", "Впишите БЦО в «Настройках маркировки»"),
                Row("Часть устройств исключена", "У них другие «Комментарии»", "Исправьте «Комментарии» и повторите"),
                Row("«Не удалось определить номер этажа»", "В имени уровня нет числа", "Окно «Маркировка», «Этажи уровней без номера…»"),
                Row("Номера идут не по кабелю", "У трасс нет этажа или разрыв в трассе", "Заполните этаж, состыкуйте концы, повторите"),
                Row("«Нет межэтажного хода» в журнале", "Трасса не доходит до перехода или у перехода другие «Комментарии»", "Доведите трассу до 300 мм, сверьте «Комментарии»"),
                Row("Длина в журнале жёлтая", "Путь прошёл через зазор, по прямой или в обход", "Проверьте трассу. Если путь верный, длину можно оставить"),
                Row("Устройства нет в журнале", "Не размечено или номер линии вне допустимого", "Прочитайте список пропущенных, разметьте устройство"),
            };
            if (system == "souye")
                rows.Add(Row("СОУЭ не размечается по трассам", "Не найден ход между этажами или оповещатель далеко от трассы", "Исправьте трассу по сообщению или разметьте вручную"));
            if (system == "aps")
                rows.Add(Row("Линия «размечена по подключению»", "Порядок линии защищён", "Используйте «Действия с АПС…» в «Диспетчере линий»"));

            yield return H("Неисправности");
            yield return Table(new[] { 1.1, 1.2, 1.3 }, rows);
        }

        private static IEnumerable<InstructionBlock> Details(string system)
        {
            yield return H("Подробности");

            yield return Sub("Длины между этажами и жёлтая подсветка");
            yield return B("Между этажами кабель идёт по нарисованным трассам через «ARBM_Межэтажный переход»: трасса должна подходить к переходу не дальше 300 мм, «Комментарии» трасс и переходов совпадают. Концы трасс стыкуйте точно (зазор до 3 мм).");
            yield return B("Если путь есть только через пересечения и зазоры до 500 мм или точный путь оказался обходом (в 1,5 раза и на 10 м длиннее), берётся короткий, а длина в Excel подсвечивается жёлтым. Жёлтой она будет и тогда, когда путь вдвое и на 30 м длиннее, чем через ближайший переход.");
            yield return B("Для транзита сохраните переходы на промежуточных этажах одной шахты. Горизонтальный участок нужен только там, где кабель выходит из шахты.");

            yield return Sub("Настройки и профили");
            yield return B("Общие правила проекта: «Настройки маркировки» → «Профили…» → «Сохранить правила в модель…». После подтверждения видна редакция профиля. В совместном проекте синхронизируйтесь с файлом хранилища, чтобы коллеги получили настройки.");
            yield return B("Пока в модели нет общих правил, плагин использует выбранный локальный профиль. Последние значения окна «Маркировка» сохраняются на компьютере пользователя.");
            yield return B("ADSK_Этаж и О_Этаж используют один стандартный GUID. В старом профиле со своим именем этажа выберите общий параметр заново. Параметр этажа можно задать выбором из списка или по GUID.");
            yield return B("«Комментарии по наборам» дают вложенным семействам (АКБ в ИВЭПР и т.п.) комментарий родителя.");
            yield return B("Уровням без номера в имени («Тех. пространство», «Кровля») задайте этаж числом: окно маркировки → «Этажи уровней без номера…», у каждого уровня свой. Значения запоминаются для проекта.");

            yield return Sub("Приборы и марки");
            if (system == "aps")
            {
                yield return B("Имя прибора «ARBM_ПС_Имя изделия» имеет вид Корпус.ARK.Номер, например M2.ARK.3. Имена приборов должны быть уникальными. У прибора не больше 2 линий.");
                yield return B("«ARBM_Корпус» — латинские буквы и цифры, уточнение можно указать в скобках (M2, UO(OW)).");
                yield return B("«Маркировка ЗКПС» в настройках: оставьте галочки у семейств АПС, которым нужно заполнять ARBM_ЗКПС, нажмите «Применить», затем сохраните профиль.");
                yield return B("Для ARBM_SP_AddressCount нужен общий целочисленный параметр экземпляра в категориях «Данные» и «Пожарная сигнализация». Если найдено одноимённое поле с другим GUID или параметр типа, сначала исправьте привязку вручную.");
                yield return B($"Пустое поле AddressCount означает один адрес. Для одного адреса в ARBM_SP_ElementMark записывается число, для нескольких — диапазон через три точки, например 95...98. Следующее устройство начнётся с 99. Старые значения с одним начальным адресом читаются с учётом количества адресов. Последний адрес линии АПС — {DeviceMarkingOperations.LineCapacity}.");
            }
            else if (system == "security")
            {
                yield return B("Извещатели СОТС — категория «Датчики», прибор — «Электрооборудование».");
                yield return B("Имя прибора — ARK.<этаж>.<номер прибора>, например ARK.3.1 или ARK.-1.2. Этаж прибора числом — тот же, что в имени.");
                yield return B("Имена уникальны, и номер прибора тоже уникален по всему зданию: адрес «прибор.шлейф» не содержит этажа (ARK.1.2 и ARK.3.2 одновременно нельзя).");
                yield return B("Маркировка записывает устройству «ARBM_ПСБ_Адрес устройства» = прибор.шлейф, ARBM_SP_ElementMark, ARBM_ПСБ_БЦО и параметр этажа числом.");
            }
            else
            {
                yield return B("Оповещатели — категория «Устройства вызова и оповещения», стойка — «Электрооборудование».");
                yield return B($"У стойки указываются «ARBM_Номер прибора», «ARBM_ПС_Имя изделия» и этаж. Для каждого прибора доступны линии 1–{SouyeLineIdentity.MaxLine}. В оповещатели записывается только выбранный номер, список приборов в стойке сохраняется.");
                yield return B("В режиме «Функциональные зоны» зона оповещателей необязательна, а стойка определяется по выбранному экземпляру Revit.");
                yield return B("Порядковый номер уникален внутри каждой линии стойки.");
                yield return B("Для стандарта ЭОМ требуется утверждённый GUID параметра «ЭОМ_Мощность_Номинальная».");
                yield return B("В режиме «Разные корпуса» при повторении номера прибора задайте трассам «ARBM_Корпус». В режиме зон общие участки могут оставаться без кода зоны.");
            }
            yield return B("Адрес СОТС/СОУЭ, оставшийся от другой системы, при маркировке очищается.");

            yield return Sub("Выбор устройств и порядок");
            yield return B("Порядок по трассам строится, только если у всех трасс линии заполнен параметр этажа. Без него плагин перечислит такие трассы и " + (system == "souye" ? "не выполнит маркировку по трассам." : "пронумерует по минимуму кабеля."));
            yield return B("Если в окне заданы «Комментарии», участвуют только устройства и трассы с этим значением. Оборудование без него или с другим значением в линию не включается, его номера не сдвигаются; «Диспетчер линий» покажет его отдельной линией.");
            yield return B("Ручной порядок: добавляйте устройства кликом, Ctrl или рамкой, можно переключаться между вкладками видов. Рамка добавляет устройства сверху вниз, затем слева направо; быстрые клики, переданные Revit одной группой, упорядочиваются так же.");
            yield return B("«Устройства и порядок» позволяют переставить или исключить устройство. Для точной последовательности используйте «Точные клики», Esc завершает набор на текущем виде.");
            yield return B("«Выделить накопленное на виде» покажет выбранное. Если Revit пропустил выделение, сохраните его на плане и нажмите «Добавить текущее выделение».");
            yield return B("Если есть ошибка, выбор сохранится. «Отмена» или Esc в окне маркировки закрывает его без записи.");

            yield return Sub("Правка линий");
            yield return B("Продолжение линии: палитра показывает линию и активный профиль, номера линии сохраняются. «Настроить маркировку…» открывает полную форму.");
            yield return B("Линию для «Добавить устройство» и «Удалить устройство» выбирают в таблице и нажимают «Указать на плане»; если строку не выбирать, линию определит клик по любому её устройству. Новые устройства должны иметь «Комментарии» линии. Если диапазоны пересекаются, проверьте сдвиг в предпросмотре.");
            yield return B("Перед «Удалить линию» сверьте линии и количество устройств. БЦО, этаж, «Комментарии» и ЗКПС сохраняются.");
            if (system == "aps")
            {
                yield return B("Линия «По подключению»: «Добавить без перенумерации…» и «Исключить без перенумерации…» сохраняют адреса остальных устройств. Для исключения введите начальные адреса, например 95 для диапазона 95...98. Для защищённого шлейфа подтвердите добавление в конец порядка подключения.");
                yield return B("В режиме «По адресам» команда «Обновить маркировку по порядку…» показывает предпросмотр перенумерации.");
            }

            yield return Sub("Кабельный журнал");
            if (system == "aps")
            {
                yield return B("Журнал использует сохранённый режим каждого шлейфа: по адресам или по порядку подключения. Если изменились состав или адреса шлейфа по подключению, проверьте порядок только для показанных шлейфов. Номера устройств сохраняются.");
                yield return B("В формах AerBIM и А3 проверьте подписи начала и конца кабеля, например M2.7.BTH.1.95...98(3.16).");
                yield return B($"Если журнал сообщает об ошибке, проверьте этаж, номера устройств и имя прибора. Устройства с номером линии вне диапазона 1–{DeviceMarkingOperations.MaxApsLine} перечисляются среди пропущенных.");
            }
            if (system == "souye")
            {
                yield return B("Записи сгруппированы по прибору и линии. Длины считаются по трассам с подходящими «Комментариями», в режиме «Разные корпуса» учитывается и корпус.");
                yield return B("Если расчётное сечение превышает предел каталога, журнал сохраняется целиком: в строках такого шлейфа указано требуемое сечение, в итогах есть предупреждение.");
            }
            yield return B("В форме А3 способы прокладки берутся из «УГО Вид Засечки» участков маршрута: «В лотке» — в лоток, остальные согласованные типы — в скрытую трубу. Коэффициент, округление и запас распределяются пропорционально; сумма граф равна проектной длине. Служебные соединения и длины без маршрута относятся к скрытой трубе. Открытая прокладка, стояк и фактические данные пустые.");
            yield return B("В форме А3 первый лист содержит 44 строки и большой штамп, последующие — по 49 строк и компактный штамп. Печать настроена на полный формат А3. Редактируйте значения на вкладке «Полный КЖ» — печатные листы связаны с ней формулами. Добавление новых строк сверх выгруженного количества требует повторной выгрузки.");
        }

        public static void Show(UIApplication app, string title, IReadOnlyList<InstructionBlock> blocks)
        {
            if (OpenWindows.TryGetValue(title, out Window existing))
            {
                if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            var window = new Window
            {
                Title = title,
                Width = 820,
                Height = 720,
                MinWidth = 560,
                MinHeight = 400,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                FontSize = 13,
                ShowInTaskbar = false,
            };
            UI.AerBimAppearance.Apply(window);

            var content = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            content.Children.Add(Section(title, 18));
            Render(content, blocks);

            var scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            // Поля с выделяемым текстом перехватывают колесо мыши, поэтому прокрутка задаётся здесь.
            scroll.PreviewMouseWheel += (object s, MouseWheelEventArgs e) =>
            {
                scroll.ScrollToVerticalOffset(scroll.VerticalOffset - e.Delta / 2.0);
                e.Handled = true;
            };

            var close = new Button { Content = "Закрыть", Width = 110, Margin = new Thickness(0, 8, 20, 12), HorizontalAlignment = HorizontalAlignment.Right, IsDefault = true };
            close.Click += (s, e) => window.Close();
            var root = new DockPanel();
            DockPanel.SetDock(close, Dock.Bottom);
            root.Children.Add(close);
            root.Children.Add(scroll);
            window.Content = root;

            new WindowInteropHelper(window).Owner = app.MainWindowHandle;
            window.Closed += (s, e) => OpenWindows.Remove(title);
            window.Show();
            OpenWindows.Add(title, window);
        }

        private static void Render(StackPanel content, IReadOnlyList<InstructionBlock> blocks)
        {
            int step = 0;
            foreach (InstructionBlock block in blocks)
            {
                switch (block.Kind)
                {
                    case InstructionKind.Heading:
                        step = 0;
                        content.Children.Add(Section(block.Text, 15));
                        break;
                    case InstructionKind.SubHeading:
                        step = 0;
                        content.Children.Add(Section(block.Text, 13));
                        break;
                    case InstructionKind.Text:
                        TextBox text = Selectable(block.Text);
                        text.Margin = new Thickness(0, 4, 0, 4);
                        content.Children.Add(text);
                        break;
                    case InstructionKind.Step:
                        content.Children.Add(Marked(++step + ".", block.Text, 8));
                        break;
                    case InstructionKind.Dash:
                        content.Children.Add(Marked("–", block.Text, 34));
                        break;
                    case InstructionKind.Bullet:
                        content.Children.Add(Marked("•", block.Text, 8));
                        break;
                    case InstructionKind.Check:
                        content.Children.Add(Marked("Контроль:", block.Text, 8, true));
                        break;
                    case InstructionKind.Table:
                        content.Children.Add(TableGrid(block));
                        break;
                }
            }
        }

        private static TextBlock Section(string text, double size)
        {
            var caption = new TextBlock
            {
                Text = text,
                FontSize = size,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, size > 13 ? 14 : 10, 0, 6),
            };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "AerBim.SectionForeground");
            return caption;
        }

        /// <summary>Текст, который можно выделить и скопировать.</summary>
        private static TextBox Selectable(string text) => new TextBox
        {
            Text = text,
            IsReadOnly = true,
            IsTabStop = false,
            TextWrapping = TextWrapping.Wrap,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
        };

        private static DockPanel Marked(string mark, string text, double indent, bool bold = false)
        {
            var row = new DockPanel { Margin = new Thickness(indent, bold ? 6 : 2, 0, 2) };
            var label = new TextBlock { Text = mark, MinWidth = 22, Margin = new Thickness(0, 0, 4, 0) };
            if (bold) label.FontWeight = FontWeights.Bold;
            DockPanel.SetDock(label, Dock.Left);
            row.Children.Add(label);
            row.Children.Add(Selectable(text));
            return row;
        }

        private static Grid TableGrid(InstructionBlock block)
        {
            var grid = new Grid { Margin = new Thickness(0, 4, 0, 6) };
            foreach (double width in block.Widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(width, GridUnitType.Star) });
            for (int r = 0; r < block.Rows.Length; r++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int c = 0; c < block.Widths.Length; c++)
                {
                    TextBox text = Selectable(block.Rows[r][c]);
                    if (r == 0) text.FontWeight = FontWeights.SemiBold;
                    else if (block.Rows[r][c] == "Вы") text.FontWeight = FontWeights.Bold;
                    var cell = new Border { Child = text, Padding = new Thickness(4, 4, 8, 4), BorderThickness = new Thickness(0, 0, 0, 1) };
                    cell.SetResourceReference(Border.BorderBrushProperty, SystemColors.ControlLightBrushKey);
                    Grid.SetRow(cell, r);
                    Grid.SetColumn(cell, c);
                    grid.Children.Add(cell);
                }
            }
            return grid;
        }
    }

    [Transaction(TransactionMode.ReadOnly)]
    public class CmdInstructionAps : RibbonCommand
    {
        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {

            JournalInstructions.Show(commandData.Application, "Кабельный журнал АПС: что сделать по порядку", JournalInstructions.Aps);
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.ReadOnly)]
    public class CmdInstructionSecurity : RibbonCommand
    {
        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {

            JournalInstructions.Show(commandData.Application, "Кабельный журнал СОТС: что сделать по порядку", JournalInstructions.Security);
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.ReadOnly)]
    public class CmdInstructionClashes : RibbonCommand
    {
        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            JournalInstructions.Show(commandData.Application, "Коллизии Navisworks: что сделать по порядку", JournalInstructions.Clashes);
            return Result.Succeeded;
        }
    }

    [Transaction(TransactionMode.ReadOnly)]
    public class CmdInstructionSouye : RibbonCommand
    {
        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {

            JournalInstructions.Show(commandData.Application, "Кабельный журнал СОУЭ: что сделать по порядку", JournalInstructions.Souye);
            return Result.Succeeded;
        }
    }
}
