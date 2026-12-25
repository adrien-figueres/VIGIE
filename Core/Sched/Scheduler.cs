using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

namespace Vigie.Core.Sched
{
    /// <summary>
    /// Le Planificateur de tâches de Windows, par son interface COM (Schedule.Service), en liaison tardive. Pas de schtasks ni de
    /// PowerShell : aucun nom de tâche ni chemin ne traverse une ligne de commande. Une tâche se désigne par son chemin complet.
    /// </summary>
    public static class Scheduler
    {
        private const int CreateOrUpdate = 6, EnumHidden = 1;

        private static object Connect()
        {
            var t = Type.GetTypeFromProgID("Schedule.Service", false) ?? throw new InvalidOperationException("Planificateur de tâches indisponible.");
            var s = Activator.CreateInstance(t);
            Call(s, "Connect");
            return s;
        }

        /// <summary>Toutes les tâches lisibles avec les droits courants. Un dossier refusé est sauté et compté.</summary>
        public static Task<(List<TaskRow> rows, int denied)> List() => Task.Run(() =>
        {
            var rows = new List<TaskRow>();
            var denied = 0;
            var s = Connect();
            var stack = new Stack<object>();
            stack.Push(Call(s, "GetFolder", "\\"));
            while (stack.Count > 0)
            {
                var f = stack.Pop();
                var folder = (string)Get(f, "Path");
                try
                {
                    var tasks = Call(f, "GetTasks", EnumHidden);
                    var n = (int)Get(tasks, "Count");
                    for (var i = 1; i <= n; i++)
                    {
                        try
                        {
                            rows.Add(Row(Index(tasks, i), folder));
                        }
                        catch (Exception ex) when (Denied(ex))
                        {
                            denied++;
                        }
                    }
                    var subs = Call(f, "GetFolders", 0);
                    var m = (int)Get(subs, "Count");
                    for (var i = 1; i <= m; i++)
                    {
                        stack.Push(Index(subs, i));
                    }
                }
                catch (Exception ex) when (Denied(ex))
                {
                    denied++;
                }
            }
            return (rows, denied);
        });

        private static TaskRow Row(object t, string folder)
        {
            var path = (string)Get(t, "Path");
            var r = new TaskRow
            {
                Path = path,
                Name = (string)Get(t, "Name"),
                Folder = folder,
                State = Convert.ToInt32(Get(t, "State")),
                Enabled = (bool)Get(t, "Enabled"),
                LastResult = Convert.ToInt32(Get(t, "LastTaskResult")),
                LastRun = When(Get(t, "LastRunTime")),
                NextRun = When(Get(t, "NextRunTime")),
            };
            try
            {
                r.Xml = (string)Get(t, "Xml");
            }
            catch (Exception ex) when (Denied(ex))
            {
                r.Xml = null;
            }
            r.Spec = r.Xml != null ? SchedXml.Parse(r.Xml, path) : new TaskSpec { Folder = folder, Name = r.Name, TriggersLocked = true, ActionsLocked = true, RunAsLocked = true, LockedNote = "Définition illisible avec ces droits." };
            if (r.Xml == null)
            {
                r.Spec.SourceXml = "";
            }
            return r;
        }

        // Le Planificateur rend 30/12/1899 pour « jamais ».
        private static DateTime? When(object o) => o is DateTime d && d.Year > 1900 ? d : (DateTime?)null;

        public static Task<TaskRow> Get(string path) => Task.Run(() =>
        {
            var s = Connect();
            return Row(Call(Call(s, "GetFolder", Parent(path)), "GetTask", Leaf(path)), Parent(path));
        });

        /// <summary>Crée ou remplace. Le dossier est créé s'il manque. Renvoie le chemin enregistré.</summary>
        public static Task<string> Register(TaskSpec spec) => Task.Run(() =>
        {
            var xml = SchedXml.Render(spec);
            var (user, logon) = SchedXml.Logon(xml);
            if (logon == 1)
            {
                throw new InvalidOperationException("Cette tâche garde un mot de passe : modifiez-la dans la console Windows.");
            }
            var s = Connect();
            var folder = EnsureFolder(s, spec.Folder);
            var t = Call(folder, "RegisterTask", spec.Name, xml, CreateOrUpdate, user, null, logon, null);
            return (string)Get(t, "Path");
        });

        private static object EnsureFolder(object s, string path)
        {
            var f = Call(s, "GetFolder", "\\");
            foreach (var part in path.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    f = Call(f, "GetFolder", part);
                }
                catch (Exception ex) when (Code(ex) == unchecked((int)0x80070002) || Code(ex) == unchecked((int)0x80070003))
                {
                    f = Call(f, "CreateFolder", part, null);
                }
            }
            return f;
        }

        public static Task Run(string path) => Task.Run(() => { Call(Open(path), "Run", new object[] { null }); });

        public static Task Stop(string path) => Task.Run(() => { Call(Open(path), "Stop", 0); });

        public static Task SetEnabled(string path, bool on) => Task.Run(() => { Set(Open(path), "Enabled", on); });

        public static Task Delete(string path) => Task.Run(() =>
        {
            var s = Connect();
            Call(Call(s, "GetFolder", Parent(path)), "DeleteTask", Leaf(path), 0);
        });

        private static object Open(string path)
        {
            var s = Connect();
            return Call(Call(s, "GetFolder", Parent(path)), "GetTask", Leaf(path));
        }

        private static string Parent(string path)
        {
            var i = path.LastIndexOf('\\');
            return i <= 0 ? "\\" : path.Substring(0, i);
        }
        private static string Leaf(string path) => path.Substring(path.LastIndexOf('\\') + 1);

        /// <summary>Message lisible pour une erreur du Planificateur.</summary>
        public static string Explain(Exception ex)
        {
            ex = Unwrap(ex);
            switch ((uint)Code(ex))
            {
                case 0x80070005: return "Accès refusé : cette tâche ou ce réglage exige les droits administrateur.";
                case 0x80070002: return "Tâche introuvable : elle a peut-être été supprimée entre-temps.";
                case 0x80041318: case 0x8004131A: return "Définition refusée par Windows (XML non conforme) : " + ex.Message;
                case 0x80041316: return "Le Planificateur refuse ce compte ou ce type d'ouverture de session.";
                case 0x8007052E: return "Compte ou mot de passe refusé.";
                case 0x80070534: return "Compte inconnu de Windows.";
                case 0x80041326: return "La tâche est désactivée.";
                default: return ex.Message;
            }
        }

        public static bool Denied(Exception ex) => Code(Unwrap(ex)) == unchecked((int)0x80070005) || Unwrap(ex) is UnauthorizedAccessException;

        private static Exception Unwrap(Exception ex) => ex is TargetInvocationException t && t.InnerException != null ? t.InnerException : ex;
        private static int Code(Exception ex) => Unwrap(ex) is COMException c ? c.ErrorCode : Unwrap(ex).HResult;

        private static object Get(object o, string name) => o.GetType().InvokeMember(name, BindingFlags.GetProperty, null, o, null);
        private static object Index(object o, int i) => o.GetType().InvokeMember("Item", BindingFlags.GetProperty, null, o, new object[] { i });
        private static void Set(object o, string name, object value) => o.GetType().InvokeMember(name, BindingFlags.SetProperty, null, o, new[] { value });
        private static object Call(object o, string name, params object[] args) => o.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, o, args);
    }
}
