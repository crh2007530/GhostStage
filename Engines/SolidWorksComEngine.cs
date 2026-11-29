using System.Runtime.InteropServices;
using GhostStage.Core;

namespace GhostStage.Engines;

/// <summary>
/// Native COM automation engine for SolidWorks (SldWorks.Application) and Photoshop (Photoshop.Application).
/// Attaches to the running instance (or queries availability) for 100% zero-hijack CAD/PS automation.
/// </summary>
internal static class SolidWorksComEngine
{
    [DllImport("ole32.dll")]
    private static extern int CLSIDFromProgID([MarshalAs(UnmanagedType.LPWStr)] string lpszProgID, out Guid pclsid);

    [DllImport("oleaut32.dll")]
    private static extern int GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

    private static object? TryGetActiveComObject(string progId)
    {
        if (CLSIDFromProgID(progId, out Guid clsid) != 0) return null;
        return GetActiveObject(ref clsid, IntPtr.Zero, out object obj) == 0 ? obj : null;
    }

    public static object ExecuteSolidWorks(
        string action,
        string? propName = null,
        string? propValue = null,
        string? dimensionName = null,
        double? dimensionMeters = null,
        string? exportPath = null)
    {
        return RunSta(() =>
        {
            string act = action.Trim().ToLowerInvariant();
            bool installed = Type.GetTypeFromProgID("SldWorks.Application") is not null;

            if (act == "status")
            {
                dynamic? sw = TryGetActiveComObject("SldWorks.Application");
                if (sw is null)
                    return new { ok = true, installed, running = false, message = installed ? "SolidWorks is installed (COM ready), not currently running." : "SolidWorks COM not registered." };

                try
                {
                    dynamic? doc = sw.ActiveDoc;
                    string? title = doc is not null ? (string)doc.GetTitle() : null;
                    string? path = doc is not null ? (string)doc.GetPathName() : null;
                    int docType = doc is not null ? (int)doc.GetType() : 0;
                    return new { ok = true, installed, running = true, activeTitle = title, activePath = path, docType };
                }
                catch (Exception ex)
                {
                    return new { ok = false, installed, running = true, message = ex.Message };
                }
            }

            dynamic? app = TryGetActiveComObject("SldWorks.Application");
            if (app is null)
                return new { ok = false, channel = "solidworks-com", message = "SolidWorks is not running. Please open SolidWorks first so GhostStage can attach silently without launching a heavy splash screen." };

            dynamic? model = app.ActiveDoc;
            if (model is null)
                return new { ok = false, channel = "solidworks-com", message = "No active SolidWorks document open." };

            string activePath = string.Empty;
            try { activePath = (string)model.GetPathName(); } catch { }

            try
            {
                switch (act)
                {
                    case "get_property":
                    {
                        dynamic mgr = model.Extension.CustomPropertyManager[""];
                        string val = "", resolved = "";
                        bool wasResolved = false;
                        mgr.Get5(propName ?? string.Empty, false, out val, out resolved, out wasResolved);
                        return new { ok = true, channel = "solidworks-com", propName, value = val, resolvedValue = resolved };
                    }
                    case "set_property":
                    {
                        var backup = FileTimeMachine.BackupBeforeModify(activePath);
                        dynamic mgr = model.Extension.CustomPropertyManager[""];
                        mgr.Add3(propName ?? string.Empty, 30, propValue ?? string.Empty, 2); // 30 = swCustomInfoText, 2 = DeleteAndAdd
                        return new { ok = true, channel = "solidworks-com", propName, propValue, backupId = backup?.BackupId };
                    }
                    case "set_dimension":
                    {
                        if (string.IsNullOrWhiteSpace(dimensionName) || !dimensionMeters.HasValue)
                            return new { ok = false, message = "Provide dimensionName (e.g. 'D1@Sketch1') and dimensionMeters (e.g. 0.05 for 50mm)." };
                        var backup = FileTimeMachine.BackupBeforeModify(activePath);
                        dynamic? dim = model.Parameter(dimensionName);
                        if (dim is null)
                            return new { ok = false, channel = "solidworks-com", message = $"Dimension '{dimensionName}' not found." };
                        dim.SystemValue = dimensionMeters.Value;
                        model.ForceRebuild3(false);
                        return new { ok = true, channel = "solidworks-com", dimensionName, dimensionMeters, rebuilt = true, backupId = backup?.BackupId };
                    }
                    case "rebuild":
                    {
                        bool rebuilt = (bool)model.ForceRebuild3(false);
                        return new { ok = true, channel = "solidworks-com", rebuilt };
                    }
                    case "export":
                    {
                        if (string.IsNullOrWhiteSpace(exportPath))
                            return new { ok = false, message = "Missing exportPath (e.g. C:\\out\\part.step or .stl or .pdf)." };
                        string fullOut = Path.GetFullPath(exportPath);
                        Directory.CreateDirectory(Path.GetDirectoryName(fullOut)!);
                        int errs = 0, warns = 0;
                        bool saved = (bool)model.Extension.SaveAs3(fullOut, 0, 2, null, null, ref errs, ref warns);
                        return new { ok = saved, channel = "solidworks-com", exportPath = fullOut, errors = errs, warnings = warns };
                    }
                    default:
                        return new { ok = false, message = $"Unknown solidworks action: {action}" };
                }
            }
            catch (Exception ex)
            {
                return new { ok = false, channel = "solidworks-com", message = ex.Message };
            }
        });
    }

    public static object ExecutePhotoshopScript(string extendScript)
    {
        return RunSta(() =>
        {
            dynamic? ps = TryGetActiveComObject("Photoshop.Application");
            if (ps is null)
            {
                var t = Type.GetTypeFromProgID("Photoshop.Application");
                if (t is null)
                    return new { ok = false, channel = "photoshop-com", message = "Adobe Photoshop COM (Photoshop.Application) is not installed on this machine." };
                ps = Activator.CreateInstance(t);
            }

            try
            {
                object? res = ps!.DoJavaScript(extendScript);
                return new { ok = true, channel = "photoshop-com", result = res?.ToString() ?? string.Empty };
            }
            catch (Exception ex)
            {
                return new { ok = false, channel = "photoshop-com", message = ex.Message };
            }
        });
    }

    private static object RunSta(Func<object> work)
    {
        object? result = null;
        Exception? err = null;
        var t = new Thread(() =>
        {
            try { result = work(); }
            catch (Exception ex) { err = ex; }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(45000);
        if (err is not null) return new { ok = false, message = err.Message };
        return result ?? new { ok = false, message = "CAD/PS COM call timed out." };
    }
}
