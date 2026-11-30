/* Run in Photoshop's own JavaScript engine. Set GHOSTSTAGE_PHOTOSHOP_OUTPUT to a new .psd path. */
(function () {
    var file = new File($.getenv("GHOSTSTAGE_PHOTOSHOP_OUTPUT"));
    if (!/\.psd$/i.test(file.name) || file.exists || !file.parent.exists) {
        throw new Error("Use a new .psd path in an existing folder.");
    }
    var previousDialogs = app.displayDialogs;
    var doc = null;
    try {
        app.displayDialogs = DialogModes.NO;
        doc = app.documents.add(UnitValue(320, "px"), UnitValue(240, "px"), 72,
            "GhostStage canvas verification", NewDocumentMode.RGB, DocumentFill.WHITE);
        var layer = doc.artLayers.add();
        layer.name = "GhostStage rectangle";
        var color = new SolidColor();
        color.rgb.hexValue = "2080C0";
        doc.selection.select([[40, 30], [200, 30], [200, 160], [40, 160]]);
        doc.selection.fill(color);
        doc.selection.deselect();
        doc.saveAs(file, new PhotoshopSaveOptions(), false, Extension.LOWERCASE);
        doc.close(SaveOptions.DONOTSAVECHANGES);
        doc = null;
        doc = app.open(file);
        var saved = doc.artLayers.getByName("GhostStage rectangle");
        var pixel = doc.colorSamplers.add([UnitValue(100, "px"), UnitValue(90, "px")]);
        var result = pixel.color.rgb.hexValue;
        if (doc.width.as("px") !== 320 || doc.height.as("px") !== 240 ||
            saved.bounds[0].as("px") !== 40 || saved.bounds[3].as("px") !== 160 ||
            result.toUpperCase() !== "2080C0") {
            throw new Error("Saved Photoshop canvas did not match the expected layer or pixel color.");
        }
        return "VERIFIED 320x240 GhostStage rectangle #" + result;
    } finally {
        try {
            if (doc) doc.close(SaveOptions.DONOTSAVECHANGES);
        } finally {
            app.displayDialogs = previousDialogs;
        }
    }
})();
