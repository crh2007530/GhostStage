param(
    [Parameter(Mandatory)][ValidateSet('excel','word','powerpoint')][string]$App,
    [Parameter(Mandatory)][string]$Output
)
$ErrorActionPreference = 'Stop'
$products = @{
    excel = @('Excel.Application', 'EXCEL', '.xlsx')
    word = @('Word.Application', 'WINWORD', '.docx')
    powerpoint = @('PowerPoint.Application', 'POWERPNT', '.pptx')
}
$product = $products[$App]
if (![System.IO.Path]::IsPathRooted($Output) -or [IO.Path]::GetExtension($Output) -ne $product[2] -or
    (Test-Path -LiteralPath $Output) -or !(Test-Path -LiteralPath ([IO.Path]::GetDirectoryName($Output)) -PathType Container)) {
    throw 'An unused absolute output filename is required.'
}
$until = [DateTime]::UtcNow.AddSeconds(12)
while (Get-Process -Name $product[1] -ErrorAction SilentlyContinue) {
    if ([DateTime]::UtcNow -ge $until) {
        throw 'An existing Office session is open. This verification only uses a fresh session.'
    }
    Start-Sleep -Milliseconds 200
}

$office = $document = $sheet = $content = $slide = $box = $null
$ownsSession = $false
$magic = 'GhostStage Background Verification'
$missing = [Type]::Missing
try {
    $office = New-Object -ComObject $product[0]
    $documentCount = switch ($App) {
        'excel' { $office.Workbooks.Count }
        'word' { $office.Documents.Count }
        'powerpoint' { $office.Presentations.Count }
    }
    if ($documentCount -ne 0) { throw 'Office returned a session with an open document.' }
    $ownsSession = $true
    $office.AutomationSecurity = 3
    $version = [string]$office.Version
    if ($App -eq 'excel') {
        $office.Visible = $false
        $office.DisplayAlerts = $false
        $office.EnableEvents = $false
        $document = $office.Workbooks.Add(-4167)
        $sheet = $document.Worksheets.Item(1)
        $sheet.Name = 'Orders'
        $sheet.Range('A1').Value2 = 'Quantity'
        $sheet.Range('B1').Value2 = 'Unit price'
        $sheet.Range('C1').Value2 = 'Total'
        $sheet.Range('A2').Value2 = 3.0
        $sheet.Range('B2').Value2 = 18.5
        $sheet.Range('C2').Formula = '=A2*B2'
        $sheet.Range('A4').Value2 = $magic
        $document.SaveAs($Output, 51)
        $document.Close($false)
        $document = $null
        $document = $office.Workbooks.Open($Output, 0, $true)
        $sheet = $document.Worksheets.Item(1)
        $total = [double]$sheet.Range('C2').Value2
        $formula = [string]$sheet.Range('C2').Formula
        if ($sheet.Name -cne 'Orders' -or $formula -cne '=A2*B2' -or $total -ne 55.5 -or
            $sheet.Range('A4').Value2 -cne $magic -or $sheet.Range('A2').Value2 -ne 3 -or $sheet.Range('B2').Value2 -ne 18.5) {
            throw 'Excel reopen did not return the expected sheet, values, and formula.'
        }
        $evidence = @{ sheet = $sheet.Name; formula = $formula; calculatedTotal = $total }
    } elseif ($App -eq 'word') {
        $office.Visible = $false
        $office.DisplayAlerts = 0
        $document = $office.Documents.Add($missing, $false, 0, $false)
        $document.Content.Text = "$magic`rReviewed on reopen."
        $content = $document.Paragraphs.Item(1).Range
        $content.Font.Bold = 1
        $document.SaveAs2($Output, 16, $false, '', $false)
        $document.Close(0)
        $document = $null
        $document = $office.Documents.Open($Output, $false, $true, $false, $missing, $missing, $false,
            $missing, $missing, $missing, $missing, $false)
        $paragraphs = [int]$document.Paragraphs.Count
        $title = ([string]$document.Paragraphs.Item(1).Range.Text).TrimEnd("`r", "`n")
        $body = ([string]$document.Paragraphs.Item(2).Range.Text).TrimEnd("`r", "`n")
        if ($paragraphs -ne 2 -or $title -cne $magic -or $body -cne 'Reviewed on reopen.' -or
            $document.Paragraphs.Item(1).Range.Font.Bold -ne -1) {
            throw 'Word reopen did not return the expected text and formatting.'
        }
        $evidence = @{ paragraphs = $paragraphs; title = $title; body = $body; headingBold = $true }
    } else {
        $office.DisplayAlerts = 1
        $document = $office.Presentations.Add(0)
        foreach ($index in 1,2) {
            $slide = $document.Slides.Add($index, 12)
            $box = $slide.Shapes.AddTextbox(1, 45, 40, 480, 75)
            $box.Name = 'Verification title'
            $box.TextFrame.TextRange.Text = "$magic - $index"
        }
        $document.SaveAs($Output, 24)
        $document.Close()
        $document = $null
        $document = $office.Presentations.Open($Output, -1, 0, 0)
        $titles = @(foreach ($index in 1,2) {
            [string]$document.Slides.Item($index).Shapes.Item('Verification title').TextFrame.TextRange.Text
        })
        if ($document.Slides.Count -ne 2 -or $titles[0] -cne "$magic - 1" -or $titles[1] -cne "$magic - 2") {
            throw 'PowerPoint reopen did not return the expected slides and text.'
        }
        $evidence = @{ slides = $document.Slides.Count; titles = $titles }
    }
    if (![IO.File]::Exists($Output) -or (Get-Item -LiteralPath $Output).Length -eq 0) { throw 'No document was saved.' }
    @{ app = $App; officeVersion = $version; file = $Output; reopened = $true; values = $evidence } | ConvertTo-Json -Depth 5 -Compress
} finally {
    try {
        if ($null -ne $document) {
            switch ($App) {
                'excel' { $document.Close($false) }
                'word' { $document.Close(0) }
                'powerpoint' { $document.Saved = -1; $document.Close() }
            }
        }
    } finally {
        $document = $sheet = $content = $slide = $box = $null
        if ($null -ne $office) {
            try { if ($ownsSession) { $office.Quit() } }
            finally { [void][Runtime.InteropServices.Marshal]::FinalReleaseComObject($office); $office = $null }
        }
        if ($ownsSession) {
            [GC]::Collect()
            [GC]::WaitForPendingFinalizers()
        }
    }
}
