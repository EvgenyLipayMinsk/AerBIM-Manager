using System;
using System.Collections.Generic;
using System.Linq;
using ARBM.CableJournalExporter.Commands;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using AerBIM.Manager.Core;
using AerBIM.Manager.UI;

namespace AerBIM.Manager
{
    /// <summary>Единый журнал запуска и результата команд ленты.</summary>
    public abstract class RibbonCommand : IExternalCommand
    {
        protected virtual string CommandName => GetType().Name;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            string name = CommandName;
            string document = commandData.Application.ActiveUIDocument?.Document?.Title ?? "нет документа";
            var timer = System.Diagnostics.Stopwatch.StartNew();
            PluginLog.Info("command.start", $"{name} | {document}");
            try
            {
                Result result = ExecuteCommand(commandData, ref message, elements);
                switch (result)
                {
                    case Result.Succeeded:
                        PluginLog.Info("command.end", $"{name} | Succeeded | {timer.ElapsedMilliseconds} мс" +
                            (string.IsNullOrEmpty(message) ? "" : " | " + message));
                        break;
                    case Result.Cancelled:
                        PluginLog.Info("command.cancel", $"{name} | {timer.ElapsedMilliseconds} мс");
                        break;
                    default:
                        PluginLog.Warn("command.failed", $"{name} | {message}");
                        break;
                }
                return result;
            }
            catch (Exception ex) when (ex is Autodesk.Revit.Exceptions.OperationCanceledException || ex is OperationCanceledException)
            {
                PluginLog.Info("command.cancel", $"{name} | {timer.ElapsedMilliseconds} мс");
                return Result.Cancelled;
            }
            catch (RevitTransactionException ex)
            {
                PluginLog.Warn("command.notcommitted", $"{name} | {timer.ElapsedMilliseconds} мс | {ex.Message}");
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                PluginLog.Error("command.crash", ex, $"{name} | {timer.ElapsedMilliseconds} мс");
                throw;
            }
        }

        protected abstract Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements);
    }

    /// <summary>Дополняет журналирование контекстом проекта и переключения видов.</summary>
    public abstract class GuardedCommand<TCommand> : RibbonCommand where TCommand : IExternalCommand, new()
    {
        protected override string CommandName => typeof(TCommand).Name;

        protected override Result ExecuteCommand(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument ui = commandData.Application.ActiveUIDocument;
            ViewSession.Ui = ui; // команды на нескольких видах открывают их по очереди
            try
            {
                using (MarkingSettings.ModelScope(ui?.Document))
                    return BeforeCommand(commandData.Application)
                        ? new TCommand().Execute(commandData, ref message, elements)
                        : Result.Cancelled;
            }
            finally
            {
                ViewSession.Ui = null;
            }
        }

        /// <summary>Шаг перед командой; false — команда не запускается.</summary>
        protected virtual bool BeforeCommand(UIApplication uiApp) => true;
    }

    /// <summary>Команды кабельного журнала: перед запуском проверяется среда.</summary>
    public abstract class GuardedJournalCommand<TCommand> : GuardedCommand<TCommand> where TCommand : IExternalCommand, new()
    {
        protected abstract string SystemKey { get; }

        protected override bool BeforeCommand(UIApplication uiApp) =>
            ProjectGuard.AllowJournal(uiApp, SystemKey, CommandName);
    }

    /// <summary>Информационные окна, скрытые галочкой. Живёт до закрытия Revit и нигде не сохраняется.</summary>
    internal static class SessionWindows
    {
        public const string CheckText = "Больше не показывать это окно";
        private static readonly HashSet<string> Hidden = new HashSet<string>();

        public static void Hide(string window) => Hidden.Add(window);

        public static bool IsHidden(string window) => Hidden.Contains(window);

        /// <summary>Сообщение о результате; скрытое окно не показывается.</summary>
        public static void Inform(string window, string title, string text)
        {
            if (IsHidden(window)) return;
            var dialog = new TaskDialog(title) { MainContent = text, CommonButtons = TaskDialogCommonButtons.Ok, VerificationText = CheckText };
            dialog.Show();
            if (dialog.WasVerificationChecked()) Hide(window);
        }

        /// <summary>Скрыть можно только подтверждение без предупреждений.</summary>
        public static bool Confirm(string window, string title, string text, bool hasWarnings = false)
        {
            if (!hasWarnings && IsHidden(window))
            {
                PluginLog.Info("confirmation.auto", window);
                return true;
            }
            var dialog = new TaskDialog(title)
            {
                MainContent = text,
                CommonButtons = TaskDialogCommonButtons.Yes | TaskDialogCommonButtons.No,
            };
            if (!hasWarnings) dialog.VerificationText = CheckText;
            if (dialog.Show() != TaskDialogResult.Yes) return false;
            if (!hasWarnings && dialog.WasVerificationChecked()) Hide(window);
            return true;
        }
    }

    internal static class ProjectGuard
    {
        /// <summary>Проверяет среду перед маркировкой выбранной системы.</summary>
        public static bool AllowMarking(UIApplication uiApp, MarkDevicesRequest request, string command = "marking")
        {
            Document doc = uiApp.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                return true; // параметры проекта к семейству не относятся
            }

            return Allow(uiApp, doc, new EnvironmentPlan
            {
                Command = $"{command}-{request.System}",
                Title = "Проверка перед маркировкой: " + SystemLabel(request.System),
                System = request.System,
                IsMarking = true,
                Requirements = floor => EnvironmentCheck.Marking(request, floor),
            });
        }

        /// <summary>Проверяет среду перед кабельным журналом.</summary>
        public static bool AllowJournal(UIApplication uiApp, string system, string command)
        {
            Document doc = uiApp.ActiveUIDocument?.Document;
            if (doc == null || doc.IsFamilyDocument)
            {
                TaskDialog.Show("Кабельный журнал", doc == null
                    ? "Откройте проект."
                    : "Открыто семейство. Кабельный журнал формируется только в проекте.");
                return false;
            }

            return Allow(uiApp, doc, new EnvironmentPlan
            {
                Command = command,
                Title = "Проверка перед КЖ: " + SystemLabel(system),
                System = system,
                Requirements = floor => EnvironmentCheck.Journal(system, floor, MarkingSettings.CurrentJournal().SouyeFunctionalZones),
            });
        }

        private static string SystemLabel(string system) => system == "aps" ? "АПС" : system == "souye" ? "СОУЭ" : "СОТС";

        private static bool Allow(UIApplication uiApp, Document doc, EnvironmentPlan plan)
        {
            List<EnvironmentFinding> findings = EnvironmentCheck.Check(doc, plan);
            if (findings.Count == 0) return true;
            PluginLog.Info("environment.issues", plan.Title + " | " + string.Join("; ", findings.Select(f => $"{f.Parameter}: {f.State}")));

            // Только «Желательно» — напоминаем один раз за сеанс.
            if (findings.All(f => f.Optional))
            {
                string key = $"environment|{plan.Command}|{(string.IsNullOrEmpty(doc.PathName) ? doc.Title : doc.PathName)}";
                if (SessionWindows.IsHidden(key)) return true;
                SessionWindows.Hide(key);
            }

            var window = new EnvironmentCheckWindow(uiApp, plan, findings);
            new System.Windows.Interop.WindowInteropHelper(window).Owner = uiApp.MainWindowHandle;
            return window.ShowDialog() == true;
        }
    }

    [Transaction(TransactionMode.Manual)] public class GuardRemoveParameters : GuardedCommand<CmdRemoveParameters> { }
    [Transaction(TransactionMode.Manual)] public class GuardAddSharedParameters : GuardedCommand<CmdAddSharedParameters> { }
    [Transaction(TransactionMode.Manual)] public class GuardMarkDevices : GuardedCommand<CmdMarkDevices> { }

    [Transaction(TransactionMode.Manual)]
    public class GuardJournalSecurityAll : GuardedJournalCommand<ExportCableJournalCommand>
    {
        protected override string SystemKey => "security";
    }

    [Transaction(TransactionMode.Manual)]
    public class GuardJournalSecurityByParam : GuardedJournalCommand<ExportCableJournalByParamCommand>
    {
        protected override string SystemKey => "security";
    }

    [Transaction(TransactionMode.Manual)]
    public class GuardJournalAps : GuardedJournalCommand<ExportApsCableJournalCommand>
    {
        protected override string SystemKey => "aps";
    }

    [Transaction(TransactionMode.Manual)]
    public class GuardJournalApsConnection : GuardedJournalCommand<ExportApsConnectionJournalCommand>
    {
        protected override string SystemKey => "aps";
    }

    [Transaction(TransactionMode.Manual)]
    public class GuardJournalSouye : GuardedJournalCommand<ExportSouyeCableJournalCommand>
    {
        protected override string SystemKey => "souye";
    }
}
