using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using static AerBIM.Manager.Core.Piping.PipeGeometry;

namespace AerBIM.Manager.Core.Clashes
{
    /// <summary>
    /// Коллизии текущей модели с самой собой и со связями. Считается короткими порциями (<see cref="Step"/>),
    /// между порциями хранятся только ID, габариты и копии тел, но не элементы. Модель не меняется.
    /// </summary>
    internal sealed class ModelClashCheck
    {
        private const int Limit = 5000;
        private const int SolidCacheSize = 2000;   // элементов
        private const int LoggedFailures = 20;
        private const long None = -1;

        private sealed class Source
        {
            public ElementId LinkId;          // null — текущая модель
            public string LinkUniqueId = "";
            public string Label = "";
            public Transform ToHost = Transform.Identity;
            public long Instance => LinkId == null ? None : RevitIds.IdOf(LinkId);
        }

        private sealed class Item
        {
            public Source Source;
            public ElementId Id;
            public string UniqueId;
            public XYZ Min, Max;
            // Для правил «не коллизия»: у изоляции — основной элемент, у вложенного семейства — корневое.
            public long Number, Primary, Root, Host = None, FaceLink = None, FaceElement = None;
            public long CurtainWall = None;   // у панели и импоста — их витражная стена
        }

        private sealed class Body
        {
            public Solid Solid;
            public XYZ Min, Max;
        }

        private sealed class Overlap
        {
            public double DepthMm, Largest;
            public XYZ Point, Min, Max;
            public string Error;
        }

        private readonly Document _doc;
        private readonly ModelClashSettings _settings;
        private readonly ElementId _viewId;
        private readonly List<ElementId> _selection;
        private readonly List<Source> _links = new List<Source>();
        private readonly Source _host = new Source();
        private readonly Stopwatch _watch = new Stopwatch();
        private readonly Dictionary<Item, LinkedListNode<(Item item, List<Body> bodies)>> _cache =
            new Dictionary<Item, LinkedListNode<(Item, List<Body>)>>();
        private readonly LinkedList<(Item item, List<Body> bodies)> _recent = new LinkedList<(Item, List<Body>)>();
        private readonly HashSet<Item> _noSolids = new HashSet<Item>();
        private readonly HashSet<Item> _broken = new HashSet<Item>();
        private readonly List<ModelClashSkipped> _skipped = new List<ModelClashSkipped>();
        private readonly List<ModelClashPair> _failedList = new List<ModelClashPair>();
        private readonly List<string> _scopeAlerts = new List<string>();
        private int _booleanFailed;
        private readonly ModelClashResult _result;
        private IEnumerator<bool> _steps;
        private int _slice, _logged;
        private bool _finished, _joinLogged, _truncated, _cancelled;

        public string Stage { get; private set; } = "Подготовка";
        public int Done { get; private set; }
        public int Total { get; private set; }
        public int Found => _result.Clashes.Count;
        /// <summary>Идёт проверка пар: до этого сохранять нечего.</summary>
        public bool Checking { get; private set; }
        /// <summary>Причина досрочной остановки (закрыта модель, выгружена связь).</summary>
        public string StopReason { get; private set; }
        /// <summary>База модели, в которую пишется результат.</summary>
        public string StorePath { get; }
        /// <summary>Место в профиле на случай, если общая папка пропадёт во время проверки.</summary>
        public string ProfileStore { get; }

        public ModelClashCheck(Document doc, ModelClashSettings settings, ElementId viewId, ICollection<ElementId> selection,
            ClashLocation location)
        {
            _doc = doc;
            _settings = settings;
            _viewId = viewId;
            _selection = selection?.ToList() ?? new List<ElementId>();
            StorePath = location.Store;
            ProfileStore = location.ProfileStore;
            settings.ViewUniqueId = settings.Scope == ModelClashScope.View ? doc.GetElement(viewId)?.UniqueId ?? "" : "";
            _result = new ModelClashResult
            {
                Settings = settings,
                CheckedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff"),
                Model = doc.Title,
                ScopeName = settings.Scope == ModelClashScope.Selection ? $"Выделенные элементы ({_selection.Count})"
                    : settings.Scope == ModelClashScope.View ? $"Вид «{doc.GetElement(viewId)?.Name}»" : "Вся модель",
            };
        }

        /// <summary>Идентификатор модели: путь файла-хранилища, иначе путь файла, иначе заголовок. Диск не читается.</summary>
        public static string ModelPathOf(Document doc)
        {
            string path = CentralPath(doc);
            if (string.IsNullOrEmpty(path)) path = doc.PathName;
            return string.IsNullOrEmpty(path) ? doc.Title : path;
        }

        /// <summary>Файл, рядом с которым будет общая папка коллизий; null — его нет, причина в reason.</summary>
        public static string SharedSourceOf(Document doc, out string reason)
        {
            reason = "модель отсоединена от хранилища";
            if (doc.IsDetached) return null;
            reason = doc.IsWorkshared ? "не удалось определить файл-хранилище" : "модель не сохранена";
            string path = doc.IsWorkshared ? CentralPath(doc) : doc.PathName;
            return string.IsNullOrEmpty(path) ? null : path;
        }

        private static string CentralPath(Document doc)
        {
            if (!doc.IsWorkshared) return null;
            try
            {
                ModelPath central = doc.GetWorksharingCentralModelPath();
                return central == null ? null : ModelPathUtils.ConvertModelPathToUserVisiblePath(central);
            }
            catch (Autodesk.Revit.Exceptions.ApplicationException ex)
            {
                PluginLog.Warn("clash.model.central", ex.Message);
                return null;
            }
        }

        /// <summary>Все экземпляры связей с различимыми названиями; выгруженные — с Loaded = false.</summary>
        public static List<(RevitLinkInstance Instance, string Label, bool Loaded)> Links(Document doc)
        {
            var all = new FilteredElementCollector(doc).OfClass(typeof(RevitLinkInstance)).Cast<RevitLinkInstance>()
                .OrderBy(link => RevitIds.IdOf(link.Id))
                .Select(link =>
                {
                    Document linked = link.GetLinkDocument();
                    return (Instance: link, Title: linked?.Title ?? link.Name.Split(':')[0].Trim(), Loaded: linked != null);
                }).ToList();
            return all.GroupBy(link => link.Title, StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
                .SelectMany(group => group.Select((link, index) =>
                    (link.Instance, group.Count() > 1 ? $"{link.Title} (вставка {index + 1})" : link.Title, link.Loaded)))
                .ToList();
        }

        /// <summary>Почему выгруженная связь недоступна: закрыт набор вставки или типа связи, иначе просто не загружена.</summary>
        public static string NotLoadedReason(RevitLinkInstance link)
        {
            Element type = link.Document.GetElement(link.GetTypeId());
            string closed = ClashRevit.ClosedWorkset(link) ?? (type == null ? null : ClashRevit.ClosedWorkset(type));
            return closed == null ? "не загружена" : $"не загружена: закрыт рабочий набор {closed}";
        }

        /// <summary>Работает не дольше порции (плюс одна неделимая операция). true — проверка закончена.</summary>
        public bool Step(int sliceMs)
        {
            if (_finished) return true;
            if (!_doc.IsValidObject) return Stop("Модель закрыта. Проверка остановлена.");
            foreach (Source link in _links)
                if ((_doc.GetElement(link.LinkId) as RevitLinkInstance)?.GetLinkDocument() == null)
                    return Stop($"Связь «{link.Label}» выгружена или удалена. Проверка остановлена.");
            _slice = sliceMs;
            _watch.Restart();
            if (_steps == null) _steps = Run().GetEnumerator();
            if (!_steps.MoveNext()) Finish();
            return _finished;
        }

        /// <summary>Остановить с тем, что уже найдено. Revit API не вызывается.</summary>
        public void Cancel()
        {
            if (_finished) return;
            _cancelled = true;
            Finish();
        }

        /// <summary>О чём сообщить всплывающим окном: предел, досрочная остановка не пользователем, выгруженная связь, закрытый набор.</summary>
        public List<string> Alerts()
        {
            var alerts = _scopeAlerts.ToList();
            if (_truncated) alerts.Add($"Найдено {Limit} коллизий — проверка остановлена. Уменьшите область или состав категорий.");
            if (StopReason != null) alerts.Add(StopReason);
            return alerts;
        }

        private bool Stop(string reason)
        {
            StopReason = reason;
            Finish();
            return true;
        }

        private void Finish()
        {
            _finished = true;
            _steps?.Dispose();
            _cache.Clear();
            _recent.Clear();
        }

        public ModelClashResult Result()
        {
            _result.Complete = _finished && !_cancelled && !_truncated && _scopeAlerts.Count == 0 && StopReason == null &&
                Checking && Done >= Total;
            _result.NoSolidElements = _noSolids.Count;
            var warnings = _result.Warnings.Concat(Alerts()).ToList();
            if (_result.FailedPairs > 0) warnings.Add($"Не удалось проверить пар: {_result.FailedPairs}. Первые {LoggedFailures} — в логе плагина.");
            if (_noSolids.Count > 0) warnings.Add($"Элементы без твёрдых тел (сетки и т. п.) не проверены: {_noSolids.Count}.");
            return new ModelClashResult
            {
                Settings = _result.Settings, CheckedAt = _result.CheckedAt, Model = _result.Model, ScopeName = _result.ScopeName,
                Against = _result.Against, Complete = _result.Complete, FailedPairs = _result.FailedPairs,
                NoSolidElements = _result.NoSolidElements, Warnings = warnings, Clashes = _result.Clashes,
                Skipped = _skipped, SkippedElements = _noSolids.Count + _broken.Count,
                FailedList = _failedList, BooleanFailedPairs = _booleanFailed,
            };
        }

        private bool Expired => _watch.ElapsedMilliseconds >= _slice;

        private Document DocumentOf(Source source) =>
            source.LinkId == null ? _doc : (_doc.GetElement(source.LinkId) as RevitLinkInstance)?.GetLinkDocument();

        private Element ElementOf(Item item)
        {
            Element element = DocumentOf(item.Source)?.GetElement(item.Id);
            return element != null && element.IsValidObject ? element : null;
        }

        private IEnumerable<bool> Run()
        {
            ResolveSources();
            List<BuiltInCategory> hostCategories = ModelClashCategories.Resolve(_settings.HostGroups);
            List<BuiltInCategory> linkCategories = ModelClashCategories.Resolve(_settings.LinkGroups);
            if (hostCategories.Count == 0) throw new InvalidOperationException("Не выбраны категории текущей модели.");
            if (_links.Count > 0 && linkCategories.Count == 0) throw new InvalidOperationException("Не выбраны категории связей.");
            AddClosedWorksets(hostCategories);

            Stage = "Сбор элементов модели";
            ICollection<ElementId> ids = CollectSource(hostCategories);
            Total = ids.Count;
            if (Expired) yield return false;
            var source = new List<Item>();
            var hostItems = new Dictionary<long, Item>();
            foreach (ElementId id in ids)
            {
                Item item = MakeItem(_host, id);
                if (item != null)
                {
                    source.Add(item);
                    hostItems[item.Number] = item;
                }
                Done++;
                if (Expired) yield return false;
            }
            if (source.Count == 0)
            {
                _result.Warnings.Add("В области проверки нет элементов выбранных категорий.");
                Total = Done = 0;
                Checking = true;
                yield break;
            }

            // По ячейкам плана: соседние элементы проверяются подряд, и их тела берутся из кеша.
            double cell = SpatialGrid<Item>.DefaultCellSize;
            source = source.OrderBy(a => Math.Floor(a.Min.X / cell)).ThenBy(a => Math.Floor(a.Min.Y / cell))
                .ThenBy(a => a.Min.Z).ToList();
            var margin = new XYZ(0.01, 0.01, 0.01);
            var bounds = new Outline(
                new XYZ(source.Min(a => a.Min.X), source.Min(a => a.Min.Y), source.Min(a => a.Min.Z)) - margin,
                new XYZ(source.Max(a => a.Max.X), source.Max(a => a.Max.Y), source.Max(a => a.Max.Z)) + margin);
            if (Expired) yield return false;

            var grid = new SpatialGrid<Item>();
            var targets = new List<Source>();
            if (_settings.CheckSelf) targets.Add(_host);
            targets.AddRange(_links);
            foreach (Source target in targets)
            {
                Stage = target.LinkId == null ? "Сбор препятствий: текущая модель" : $"Сбор препятствий: {target.Label}";
                Done = 0;
                ObstacleIndex.Bounds(bounds.MinimumPoint, bounds.MaximumPoint, target.ToHost.Inverse, out XYZ min, out XYZ max);
                ids = new FilteredElementCollector(DocumentOf(target))
                    .WherePasses(new BoundingBoxIntersectsFilter(new Outline(min, max)))
                    .WherePasses(new ElementMulticategoryFilter(target.LinkId == null ? hostCategories : linkCategories))
                    .WhereElementIsNotElementType().ToElementIds();
                Total = ids.Count;
                if (Expired) yield return false;
                foreach (ElementId id in ids)
                {
                    Item item = null;
                    if (target.LinkId != null || !hostItems.TryGetValue(RevitIds.IdOf(id), out item)) item = MakeItem(target, id);
                    if (item != null) grid.Add(item, item.Min.X, item.Min.Y, item.Max.X, item.Max.Y);
                    Done++;
                    if (Expired) yield return false;
                }
            }

            Stage = "Проверено";
            Total = source.Count;
            Done = 0;
            Checking = true;
            var processed = new HashSet<long>();
            foreach (Item a in source)
            {
                if (Expired) yield return false;
                List<Item> candidates = grid.Search(a.Min.X, a.Min.Y, a.Max.X, a.Max.Y)
                    .Where(b => !ReferenceEquals(a, b) && Intersect(a.Min, a.Max, b.Min, b.Max)).ToList();
                HashSet<string> direct = null;
                HashSet<long> throughFitting = null;
                foreach (Item b in candidates)
                {
                    if (Expired) yield return false;
                    bool sameModel = b.Source.LinkId == null;
                    if (sameModel && processed.Contains(b.Number)) continue; // эта пара уже проверена со стороны b
                    if (sameModel ? Related(a, b) : a.FaceLink == b.Source.Instance && (a.FaceElement == b.Number || a.FaceElement == b.Primary))
                        continue;
                    if (sameModel)
                    {
                        if (direct == null) Connections(a, out direct, out throughFitting);
                        if (direct.Contains("host:" + b.Primary) || throughFitting.Contains(b.Primary) || Joined(a, b)) continue;
                    }

                    List<Body> first = Bodies(a);
                    if (Expired) yield return false;
                    List<Body> second = first?.Count > 0 ? Bodies(b) : null;
                    if (_broken.Contains(a) || _broken.Contains(b))
                    {
                        _result.FailedPairs++;
                        continue;
                    }
                    if (first == null || second == null) continue;

                    var overlap = new Overlap();
                    foreach (Body x in first)
                        foreach (Body y in second)
                        {
                            if (!Intersect(x.Min, x.Max, y.Min, y.Max)) continue;
                            if (Expired) yield return false;
                            if (TryAdd(overlap, x.Solid, y.Solid, out string error)) continue;
                            if (Expired) yield return false;
                            if (!TryAdd(overlap, y.Solid, x.Solid, out error)) overlap.Error = error;
                        }

                    if (overlap.DepthMm > _settings.ToleranceMm) Add(a, b, overlap);
                    else if (overlap.Error != null)
                    {
                        _result.FailedPairs++;
                        AddFailedPair(a, b);
                        if (_logged++ < LoggedFailures)
                            PluginLog.Warn("clash.model.pair", $"{a.Number} и {b.Number}" +
                                (sameModel ? "" : $" ({b.Source.Label})") + ": " + overlap.Error);
                    }
                    if (Found >= Limit)
                    {
                        _truncated = true;
                        yield break;
                    }
                }
                processed.Add(a.Number);
                Done++;
            }
        }

        private void ResolveSources()
        {
            if (_settings.CheckSelf) _result.Against.Add("текущая модель");
            var selected = new HashSet<string>(_settings.LinkUniqueIds);
            foreach (var link in Links(_doc).Where(link => selected.Contains(link.Instance.UniqueId)))
            {
                if (!link.Loaded)
                {
                    _scopeAlerts.Add($"Связь «{link.Label}» не проверена — {NotLoadedReason(link.Instance)}.");
                    continue;
                }
                _links.Add(new Source
                {
                    LinkId = link.Instance.Id, LinkUniqueId = link.Instance.UniqueId, Label = link.Label,
                    ToHost = link.Instance.GetTotalTransform(),
                });
                _result.Against.Add(link.Label);
            }
        }

        /// <summary>
        /// Элементы закрытых рабочих наборов на виде не показаны и в область «Вид» не попадают.
        /// Без предупреждения такая проверка выглядела бы полной.
        /// </summary>
        private void AddClosedWorksets(List<BuiltInCategory> categories)
        {
            if (_settings.Scope != ModelClashScope.View || !_doc.IsWorkshared) return;
            var closed = new FilteredWorksetCollector(_doc).OfKind(WorksetKind.UserWorkset).ToWorksets()
                .Where(workset => !workset.IsOpen && new FilteredElementCollector(_doc)
                    .WherePasses(new ElementWorksetFilter(workset.Id, false))
                    .WherePasses(new ElementMulticategoryFilter(categories))
                    .WhereElementIsNotElementType().FirstElementId() != ElementId.InvalidElementId)
                .Select(workset => $"«{workset.Name}»").OrderBy(name => name, StringComparer.CurrentCulture).ToList();
            if (closed.Count > 0)
                _scopeAlerts.Add($"Закрыты рабочие наборы: {string.Join(", ", closed)}. Их элементы на виде не показаны и не проверены.");
        }

        private ICollection<ElementId> CollectSource(List<BuiltInCategory> categories)
        {
            FilteredElementCollector collector;
            if (_settings.Scope == ModelClashScope.Selection)
            {
                if (_selection.Count == 0) return new List<ElementId>();
                collector = new FilteredElementCollector(_doc, _selection);
            }
            else if (_settings.Scope == ModelClashScope.View)
            {
                if (!(_doc.GetElement(_viewId) is View)) throw new InvalidOperationException("Вид проверки удалён. Повторите проверку.");
                collector = new FilteredElementCollector(_doc, _viewId);
            }
            else collector = new FilteredElementCollector(_doc);
            return collector.WherePasses(new ElementMulticategoryFilter(categories)).WhereElementIsNotElementType().ToElementIds();
        }

        /// <summary>
        /// null — элемент не участвует: удалён, снесён, вариант конструкции, трасса КЖ, без габарита
        /// или витражная стена (вместо неё проверяются панели и импосты).
        /// </summary>
        private Item MakeItem(Source source, ElementId id)
        {
            Element element = DocumentOf(source)?.GetElement(id);
            if (element?.Category == null || ClashOperations.IsRouteFamily(element)) return null;
            if (element is Wall wall && wall.CurtainGrid != null) return null;
            if (element.DemolishedPhaseId != ElementId.InvalidElementId) return null;
            if (element.DesignOption != null && !element.DesignOption.IsPrimary) return null;
            BoundingBoxXYZ box = element.get_BoundingBox(null);
            if (box == null) return null;
            ObstacleIndex.Bounds(box.Min, box.Max, source.ToHost.Multiply(box.Transform), out XYZ min, out XYZ max);
            var item = new Item
            {
                Source = source, Id = id, UniqueId = element.UniqueId, Min = min, Max = max, Number = RevitIds.IdOf(id),
            };
            Element primary = ClashProfile.Primary(element) ?? element;
            item.Primary = RevitIds.IdOf(primary.Id);
            Element root = primary;
            while ((root as FamilyInstance)?.SuperComponent is Element parent) root = parent;
            item.Root = RevitIds.IdOf(root.Id);
            // У вложенной части своей основы нет — берётся основа корневого семейства.
            var instance = element as FamilyInstance;
            if (instance != null && instance.Host == null && instance.HostFace == null) instance = root as FamilyInstance;
            if (instance != null)
            {
                if (instance.Host != null) item.Host = RevitIds.IdOf(instance.Host.Id);
                if (instance.Host is Wall curtain && curtain.CurtainGrid != null) item.CurtainWall = item.Host;
                Reference face = instance.HostFace;
                if (face != null && face.LinkedElementId != ElementId.InvalidElementId)
                {
                    item.FaceLink = RevitIds.IdOf(face.ElementId);
                    item.FaceElement = RevitIds.IdOf(face.LinkedElementId);
                }
            }
            else if (element is Railing railing && railing.HasHost) item.Host = RevitIds.IdOf(railing.HostId);
            return item;
        }

        /// <summary>Элемент и его изоляция, части одного семейства, семейство и его основа, части одного витража.</summary>
        private static bool Related(Item a, Item b) =>
            a.Primary == b.Primary || a.Root == b.Root || (a.CurtainWall != None && a.CurtainWall == b.CurtainWall) ||
            a.Host == b.Number || a.Host == b.Primary || b.Host == a.Number || b.Host == a.Primary;

        private void Connections(Item item, out HashSet<string> direct, out HashSet<long> throughFitting)
        {
            Element element = _doc.GetElement(RevitIds.ToElementId(item.Primary));
            direct = element == null ? new HashSet<string>() : ClashOperations.Connected(element);
            throughFitting = element == null ? new HashSet<long>() : ClashOperations.ConnectedThroughFitting(element);
        }

        private bool Joined(Item a, Item b)
        {
            Element first = ElementOf(a), second = ElementOf(b);
            if (first == null || second == null) return false;
            try { return JoinGeometryUtils.AreElementsJoined(_doc, first, second); }
            catch (Exception ex) when (ObstacleIndex.IsGeometryError(ex))
            {
                if (!_joinLogged) PluginLog.Warn("clash.model.join", $"{a.Number} и {b.Number}: {ex.Message}");
                _joinLogged = true;
                return false;
            }
        }

        /// <summary>Тела элемента в координатах текущей модели. Копии: не зависят от правок модели во время проверки.</summary>
        private List<Body> Bodies(Item item)
        {
            if (_cache.TryGetValue(item, out var node))
            {
                _recent.Remove(node);
                _recent.AddLast(node);
                return node.Value.bodies;
            }
            if (_broken.Contains(item)) return null;
            Element element = ElementOf(item);
            if (element == null) return null;
            var bodies = new List<Body>();
            try
            {
                var solids = new List<Solid>();
                using (var options = new Options { DetailLevel = ViewDetailLevel.Fine })
                {
                    GeometryElement geometry = element.get_Geometry(options);
                    if (geometry != null) ClashOperations.Gather(geometry, solids);
                }
                foreach (Solid solid in solids)
                {
                    Solid copy = item.Source.LinkId == null ? SolidUtils.Clone(solid)
                        : SolidUtils.CreateTransformed(solid, item.Source.ToHost);
                    BoundingBoxXYZ box = copy.GetBoundingBox();
                    ObstacleIndex.Bounds(box.Min, box.Max, box.Transform, out XYZ min, out XYZ max);
                    bodies.Add(new Body { Solid = copy, Min = min, Max = max });
                }
            }
            catch (Exception ex) when (IsFailure(ex))
            {
                _broken.Add(item);
                AddSkipped(element, item.Source, ModelClashSkipped.GeometryError);
                if (_logged++ < LoggedFailures) PluginLog.Warn("clash.model.geometry", $"{item.Number}: {ex.Message}");
                return null;
            }
            if (bodies.Count == 0 && _noSolids.Add(item)) AddSkipped(element, item.Source, ModelClashSkipped.NoSolids);
            _cache[item] = _recent.AddLast((item, bodies));
            if (_cache.Count > SolidCacheSize)
            {
                _cache.Remove(_recent.First.Value.item);
                _recent.RemoveFirst();
            }
            return bodies;
        }

        /// <summary>Описание снимается сразу: после проверки элемент может быть изменён или удалён.</summary>
        private void AddSkipped(Element element, Source source, string reason)
        {
            if (_skipped.Count < ModelClashStore.SkippedLimit)
                _skipped.Add(new ModelClashSkipped { Element = Side(element, source), Reason = reason });
        }

        private void AddFailedPair(Item a, Item b)
        {
            _booleanFailed++;
            if (_failedList.Count >= ModelClashStore.FailedListLimit) return;
            Element first = ElementOf(a), second = ElementOf(b);
            if (first != null && second != null)
                _failedList.Add(new ModelClashPair { A = Side(first, a.Source), B = Side(second, b.Source) });
        }

        private static bool IsFailure(Exception ex) =>
            ObstacleIndex.IsGeometryError(ex) || ex is Autodesk.Revit.Exceptions.InternalException;

        private static bool TryAdd(Overlap overlap, Solid a, Solid b, out string error)
        {
            error = null;
            try
            {
                using (Solid common = BooleanOperationsUtils.ExecuteBooleanOperation(a, b, BooleanOperationsType.Intersect))
                {
                    if (common == null || common.Volume <= 1e-9) return true;
                    foreach (Solid part in SolidUtils.SplitVolumes(common))
                    {
                        BoundingBoxXYZ box = part.GetBoundingBox();
                        ObstacleIndex.Bounds(box.Min, box.Max, box.Transform, out XYZ min, out XYZ max);
                        overlap.DepthMm = Math.Max(overlap.DepthMm, ObstacleIndex.PartDepthMm(box));
                        overlap.Min = overlap.Min == null ? min
                            : new XYZ(Math.Min(overlap.Min.X, min.X), Math.Min(overlap.Min.Y, min.Y), Math.Min(overlap.Min.Z, min.Z));
                        overlap.Max = overlap.Max == null ? max
                            : new XYZ(Math.Max(overlap.Max.X, max.X), Math.Max(overlap.Max.Y, max.Y), Math.Max(overlap.Max.Z, max.Z));
                        if (part.Volume <= overlap.Largest) continue;
                        overlap.Largest = part.Volume;
                        overlap.Point = part.ComputeCentroid();
                    }
                }
                return true;
            }
            catch (Exception ex) when (IsFailure(ex))
            {
                error = ex.Message;
                return false;
            }
        }

        private static bool Intersect(XYZ a, XYZ b, XYZ c, XYZ d) =>
            a.X <= d.X && c.X <= b.X && a.Y <= d.Y && c.Y <= b.Y && a.Z <= d.Z && c.Z <= b.Z;

        private void Add(Item a, Item b, Overlap overlap)
        {
            Element first = ElementOf(a), second = ElementOf(b);
            if (first == null || second == null || overlap.Point == null) return; // удалён во время проверки
            bool self = b.Source.LinkId == null;
            if (self && string.CompareOrdinal(a.UniqueId, b.UniqueId) > 0)
            {
                (a, b) = (b, a);
                (first, second) = (second, first);
            }
            ModelClashSide sideA = Side(first, a.Source), sideB = Side(second, b.Source);
            var categories = new[] { sideA.Category, sideB.Category };
            if (self) System.Array.Sort(categories, StringComparer.CurrentCulture);
            _result.Clashes.Add(new ModelClash
            {
                Key = ModelClashStore.PairKey(a.UniqueId, b.UniqueId, b.Source.LinkUniqueId),
                Test = self ? "Самопересечения" : "С моделью " + b.Source.Label,
                Group = string.Join(" × ", categories),
                Name = "Коллизия " + (Found + 1),
                DepthMm = overlap.DepthMm,
                Point = Coordinates(overlap.Point), BoxMin = Coordinates(overlap.Min), BoxMax = Coordinates(overlap.Max),
                A = sideA, B = sideB,
            });
        }

        private static double[] Coordinates(XYZ point) => new[] { point.X, point.Y, point.Z };

        private static ModelClashSide Side(Element element, Source source)
        {
            Document doc = element.Document;
            var type = doc.GetElement(element.GetTypeId()) as ElementType;
            return new ModelClashSide
            {
                Id = RevitIds.IdOf(element.Id), LinkUniqueId = source.LinkUniqueId, File = doc.Title,
                Category = element.Category?.Name ?? "", Family = type?.FamilyName ?? "", Type = type?.Name ?? "",
                Name = element.Name,
                Workset = doc.IsWorkshared ? doc.GetWorksetTable().GetWorkset(element.WorksetId)?.Name ?? "" : "",
            };
        }
    }
}
