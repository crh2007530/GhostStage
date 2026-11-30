using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using SolidWorks.Interop.sldworks;

public static class SolidWorksSketch
{
    public static string Run(int appPid, string template, string directory)
    {
        ISldWorks application = null;
        for (int attempt = 0; attempt < 120 && application == null; attempt++)
        {
            try { application = (ISldWorks)Marshal.GetActiveObject("SldWorks.Application"); }
            catch (COMException error)
            {
                if (error.HResult != unchecked((int)0x800401E3)) throw;
                System.Threading.Thread.Sleep(750);
            }
        }
        if (application == null) throw new InvalidOperationException("The private SOLIDWORKS process did not register its automation instance.");
        if (application.GetProcessID() != appPid)
            throw new InvalidOperationException("The registered SOLIDWORKS instance is outside the isolated test.");
        return Verify(application, template, Path.Combine(directory, "first.SLDPRT")) + "\n" +
            Verify(application, template, Path.Combine(directory, "replay.SLDPRT"));
    }

    private static string Verify(ISldWorks application, string template, string path)
    {
        if (File.Exists(path)) throw new IOException("Output already exists.");
        IModelDoc2 model = (IModelDoc2)application.NewDocument(template, 0, 0.0, 0.0);
        if (model == null) throw new InvalidOperationException("SOLIDWORKS did not create the test document.");
        int errors = 0, warnings = 0;
        try
        {
            Feature plane = FindFeature(model, "RefPlane");
            if (plane == null || !plane.Select2(false, 0)) throw new InvalidOperationException("Reference plane is unavailable.");
            model.SketchManager.InsertSketch(true);
            var edges = (Array)model.SketchManager.CreateCornerRectangle(0.0, 0.0, 0.0, 0.035, 0.015, 0.0);
            if (edges == null || edges.Length != 4) throw new InvalidOperationException("The rectangle was not created.");
            model.SketchManager.InsertSketch(true);
            if (!model.Extension.SaveAs(path, 0, 1, null, ref errors, ref warnings) || errors != 0 || !File.Exists(path))
                throw new IOException("Native part save did not succeed: " + errors + "/" + warnings);
        }
        finally { application.CloseDoc(model.GetTitle()); }

        int reopenErrors = 0, reopenWarnings = 0;
        var reopened = (IModelDoc2)application.OpenDoc6(path, 1, 1, "", ref reopenErrors, ref reopenWarnings);
        if (reopened == null || reopenErrors != 0) throw new IOException("Native part reopen failed: " + reopenErrors);
        try
        {
            if (!Path.GetFullPath(reopened.GetPathName()).Equals(path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("SOLIDWORKS reopened a different file.");
            Feature feature = FindFeature(reopened, "ProfileFeature");
            var sketch = feature == null ? null : feature.GetSpecificFeature2() as ISketch;
            var savedSegments = sketch == null ? null : sketch.GetSketchSegments() as Array;
            if (savedSegments == null || savedSegments.Length != 4) throw new IOException("The saved sketch is missing its four edges.");
            var lengths = savedSegments.Cast<ISketchSegment>().Select(edge => edge.GetLength() * 1000).OrderBy(length => length).ToArray();
            double[] expected = { 15, 15, 35, 35 };
            for (int i = 0; i < expected.Length; i++)
                if (Math.Abs(lengths[i] - expected[i]) > 0.001) throw new IOException("A saved edge has the wrong length.");
            return Path.GetFileName(path) + " reopened; edges (mm): " + string.Join(", ", lengths.Select(length => length.ToString("F3", CultureInfo.InvariantCulture)));
        }
        finally { application.CloseDoc(reopened.GetTitle()); }
    }

    private static Feature FindFeature(IModelDoc2 model, string kind)
    {
        for (var feature = model.FirstFeature() as Feature; feature != null; feature = feature.GetNextFeature() as Feature)
            if (feature.GetTypeName2() == kind) return feature;
        return null;
    }
}
