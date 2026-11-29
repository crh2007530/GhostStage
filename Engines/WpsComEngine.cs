using System.Runtime.InteropServices;
using GhostStage.Core;

namespace GhostStage.Engines;

/// <summary>
/// Native COM automation engine for WPS Office (KWPS / KET / KWPP) and Microsoft Office.
/// Operates completely silently in the background with 0 mouse hijack and automatic FileTimeMachine backups.
/// </summary>
internal static class WpsComEngine
{
    public static object ExecuteSpreadsheet(
        string action,
        string filePath,
        string? sheetName = null,
        string? cell = null,
        string? value = null,
        string? exportPdfPath = null)
    {
        return RunSta(() =>
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return new { ok = false, message = "Missing filePath." };

            string fullPath = Path.GetFullPath(filePath);
            string act = action.Trim().ToLowerInvariant();
            bool isWrite = act is "write_cell" or "create_and_write";

            BackupRecord? backup = null;
            if (isWrite && File.Exists(fullPath))
                backup = FileTimeMachine.BackupBeforeModify(fullPath);

            var comType = Type.GetTypeFromProgID("KET.Application")
                          ?? Type.GetTypeFromProgID("ET.Application")
                          ?? Type.GetTypeFromProgID("Excel.Application");
            if (comType is null)
                return new { ok = false, message = "Neither WPS Spreadsheets (KET.Application) nor Excel is installed." };

            dynamic? app = null;
            dynamic? wb = null;
            try
            {
                app = Activator.CreateInstance(comType)!;
                try { app.Visible = false; } catch { }
                try { app.DisplayAlerts = false; } catch { }

                if (File.Exists(fullPath))
                {
                    wb = app.Workbooks.Open(fullPath);
                }
                else if (isWrite)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    wb = app.Workbooks.Add();
                }
                else
                {
                    return new { ok = false, message = $"File not found: {fullPath}" };
                }

                dynamic ws = string.IsNullOrWhiteSpace(sheetName)
                    ? wb.Worksheets.Item[1]
                    : wb.Worksheets.Item[sheetName];

                switch (act)
                {
                    case "read_cell":
                    {
                        string addr = string.IsNullOrWhiteSpace(cell) ? "A1" : cell;
                        object? v = ws.Range[addr].Value2;
                        return new { ok = true, channel = "wps-ket-com", cell = addr, value = v?.ToString() ?? string.Empty };
                    }
                    case "write_cell":
                    case "create_and_write":
                    {
                        string addr = string.IsNullOrWhiteSpace(cell) ? "A1" : cell;
                        ws.Range[addr].Value2 = value ?? string.Empty;
                        if (File.Exists(fullPath)) wb.Save();
                        else wb.SaveAs(fullPath);
                        return new
                        {
                            ok = true,
                            channel = "wps-ket-com",
                            cell = addr,
                            value = value ?? string.Empty,
                            filePath = fullPath,
                            backupId = backup?.BackupId
                        };
                    }
                    case "list_sheets":
                    {
                        var names = new List<string>();
                        int count = (int)wb.Worksheets.Count;
                        for (int i = 1; i <= count; i++)
                            names.Add((string)wb.Worksheets.Item[i].Name);
                        return new { ok = true, channel = "wps-ket-com", sheets = names };
                    }
                    case "export_pdf":
                    {
                        string pdfOut = string.IsNullOrWhiteSpace(exportPdfPath)
                            ? Path.ChangeExtension(fullPath, ".pdf")
                            : Path.GetFullPath(exportPdfPath);
                        wb.ExportAsFixedFormat(0, pdfOut); // 0 = xlTypePDF
                        return new { ok = true, channel = "wps-ket-com", pdfPath = pdfOut };
                    }
                    default:
                        return new { ok = false, message = $"Unknown wps_excel action: {action}" };
                }
            }
            catch (Exception ex)
            {
                return new { ok = false, channel = "wps-ket-com", message = ex.Message };
            }
            finally
            {
                try { wb?.Close(false); } catch { }
                try { app?.Quit(); } catch { }
                if (wb is not null) try { Marshal.FinalReleaseComObject(wb); } catch { }
                if (app is not null) try { Marshal.FinalReleaseComObject(app); } catch { }
            }
        });
    }

    public static object ExecuteWriter(
        string action,
        string filePath,
        string? text = null,
        string? findText = null,
        string? replaceText = null,
        string? exportPdfPath = null)
    {
        return RunSta(() =>
        {
            if (string.IsNullOrWhiteSpace(filePath))
                return new { ok = false, message = "Missing filePath." };

            string fullPath = Path.GetFullPath(filePath);
            string act = action.Trim().ToLowerInvariant();
            bool isWrite = act is "append_text" or "replace_text" or "create_and_write";

            BackupRecord? backup = null;
            if (isWrite && File.Exists(fullPath))
                backup = FileTimeMachine.BackupBeforeModify(fullPath);

            var comType = Type.GetTypeFromProgID("KWPS.Application")
                          ?? Type.GetTypeFromProgID("WPS.Application")
                          ?? Type.GetTypeFromProgID("Word.Application");
            if (comType is null)
                return new { ok = false, message = "Neither WPS Writer (KWPS.Application) nor Word is installed." };

            dynamic? app = null;
            dynamic? doc = null;
            try
            {
                app = Activator.CreateInstance(comType)!;
                try { app.Visible = false; } catch { }

                if (File.Exists(fullPath))
                {
                    doc = app.Documents.Open(fullPath);
                }
                else if (isWrite)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
                    doc = app.Documents.Add();
                }
                else
                {
                    return new { ok = false, message = $"File not found: {fullPath}" };
                }

                switch (act)
                {
                    case "read_text":
                    {
                        string content = (string)doc.Content.Text;
                        return new { ok = true, channel = "wps-kwps-com", text = content };
                    }
                    case "append_text":
                    case "create_and_write":
                    {
                        doc.Content.InsertAfter(text ?? string.Empty);
                        if (File.Exists(fullPath)) doc.Save();
                        else doc.SaveAs2(fullPath);
                        return new { ok = true, channel = "wps-kwps-com", filePath = fullPath, backupId = backup?.BackupId };
                    }
                    case "replace_text":
                    {
                        dynamic find = doc.Content.Find;
                        find.ClearFormatting();
                        find.Replacement.ClearFormatting();
                        bool replaced = find.Execute(
                            findText ?? string.Empty,
                            false, false, false, false, false, true, 1, false,
                            replaceText ?? string.Empty,
                            2); // 2 = wdReplaceAll
                        doc.Save();
                        return new { ok = true, channel = "wps-kwps-com", replaced, backupId = backup?.BackupId };
                    }
                    case "export_pdf":
                    {
                        string pdfOut = string.IsNullOrWhiteSpace(exportPdfPath)
                            ? Path.ChangeExtension(fullPath, ".pdf")
                            : Path.GetFullPath(exportPdfPath);
                        doc.ExportAsFixedFormat(pdfOut, 17); // 17 = wdExportFormatPDF
                        return new { ok = true, channel = "wps-kwps-com", pdfPath = pdfOut };
                    }
                    default:
                        return new { ok = false, message = $"Unknown wps_word action: {action}" };
                }
            }
            catch (Exception ex)
            {
                return new { ok = false, channel = "wps-kwps-com", message = ex.Message };
            }
            finally
            {
                try { doc?.Close(false); } catch { }
                try { app?.Quit(); } catch { }
                if (doc is not null) try { Marshal.FinalReleaseComObject(doc); } catch { }
                if (app is not null) try { Marshal.FinalReleaseComObject(app); } catch { }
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
        return result ?? new { ok = false, message = "WPS COM call timed out." };
    }
}
