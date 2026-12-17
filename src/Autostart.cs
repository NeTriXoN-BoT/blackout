using System;
using System.IO;
using System.Runtime.InteropServices;

// "Start with Windows" = the logon task "Blackout" in Task Scheduler (enabled, pointing at this exe).
// Task Scheduler instead of the Run key: it restarts Blackout if it ever crashes.
public static class Autostart
{
    const string TaskName = "Blackout";

    static string Exe { get { return System.Reflection.Assembly.GetExecutingAssembly().Location; } }
    static string User { get { return Environment.UserDomainName + "\\" + Environment.UserName; } }

    static dynamic Service()
    {
        dynamic svc = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service"));
        svc.Connect();
        return svc;
    }

    static dynamic Task(dynamic folder)
    {
        try { return folder.GetTask(TaskName); }
        catch (COMException) { return null; }
        catch (FileNotFoundException) { return null; }
    }

    public static bool IsOn()
    {
        try
        {
            dynamic task = Task(Service().GetFolder("\\"));
            if (task == null || !(bool)task.Enabled) return false;
            foreach (dynamic a in task.Definition.Actions)
                if (string.Equals(Path.GetFullPath((string)a.Path), Path.GetFullPath(Exe), StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        catch { return false; }
    }

    // Deletes the logon task (for the uninstaller). Returns null on success, otherwise the error text.
    public static string Remove()
    {
        try
        {
            dynamic folder = Service().GetFolder("\\");
            if (Task(folder) != null) folder.DeleteTask(TaskName, 0);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    // Returns null on success, otherwise the error text.
    public static string Set(bool on)
    {
        try
        {
            dynamic svc = Service();
            dynamic folder = svc.GetFolder("\\");
            dynamic task = Task(folder);
            if (!on)
            {
                if (task != null) task.Enabled = false;
                return null;
            }
            dynamic def = svc.NewTask(0);
            def.RegistrationInfo.Description = "Disconnects monitors that are switched off and reconnects them when they are switched on.";
            def.Principal.UserId = User;
            def.Principal.LogonType = 3;          // interactive token
            def.Principal.RunLevel = 0;           // normal rights
            def.Settings.ExecutionTimeLimit = "PT0S";
            def.Settings.DisallowStartIfOnBatteries = false;
            def.Settings.StopIfGoingOnBatteries = false;
            def.Settings.StartWhenAvailable = true;
            def.Settings.MultipleInstances = 2;   // ignore new
            def.Settings.RestartCount = 3;
            def.Settings.RestartInterval = "PT1M";
            def.Settings.Enabled = true;
            dynamic trig = def.Triggers.Create(9); // at logon
            trig.UserId = User;
            dynamic act = def.Actions.Create(0);   // run program
            act.Path = Exe;
            act.WorkingDirectory = Path.GetDirectoryName(Exe);
            folder.RegisterTaskDefinition(TaskName, def, 6 /*create or update*/, null, null, 3 /*interactive token*/, null);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }
}
