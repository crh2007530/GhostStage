param(
    [Parameter(Mandatory)][string]$Installation,
    [Parameter(Mandatory)][string]$OutputRoot
)

$ErrorActionPreference = 'Stop'
$bin = (Resolve-Path -LiteralPath $Installation).Path
$root = (Resolve-Path -LiteralPath $OutputRoot).Path
foreach ($tool in 'vlib.exe', 'vlog.exe', 'vsim.exe') {
    if (!(Test-Path -LiteralPath (Join-Path $bin $tool) -PathType Leaf)) { throw "Missing ModelSim executable $tool" }
}

$results = foreach ($attempt in 'first', 'replay') {
    $directory = New-Item -ItemType Directory -Path (Join-Path $root ('modelsim-' + $attempt + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))
    $source = @'
`timescale 1ns/1ps
module counter(input wire clock, input wire reset, output reg [3:0] count);
    always @(posedge clock) begin
        if (reset) count <= 4'd0;
        else count <= count + 1'b1;
    end
endmodule

module tb;
    reg clock = 0;
    reg reset = 1;
    wire [3:0] count;
    counter dut(clock, reset, count);
    always #5 clock = !clock;
    initial begin
        @(negedge clock);
        reset = 0;
        repeat (5) @(negedge clock);
        if (count !== 4'd5) begin
            $display("GHOSTSTAGE_FAIL count=%0d", count);
            $finish;
        end
        $display("GHOSTSTAGE_PASS count=%0d", count);
        $finish;
    end
endmodule
'@
    Set-Content -LiteralPath (Join-Path $directory.FullName 'counter_tb.v') -Value $source -Encoding ascii
    Push-Location -LiteralPath $directory.FullName
    try {
        & (Join-Path $bin 'vlib.exe') work *> 'vlib.log'
        if ($LASTEXITCODE -ne 0) { throw "vlib failed in $directory" }
        & (Join-Path $bin 'vlog.exe') -work work counter_tb.v *> 'vlog.log'
        if ($LASTEXITCODE -ne 0) { throw "vlog failed in $directory" }
        & (Join-Path $bin 'vsim.exe') -c -quiet -onfinish stop -lib work tb -do 'run -all; quit -f' *> 'simulation.log'
        $exitCode = $LASTEXITCODE
        $transcript = Get-Content -LiteralPath 'simulation.log' -Raw
        $status = if ($exitCode -eq 0 -and $transcript -match '(?m)^#\s+GHOSTSTAGE_PASS count=5\s*$') {'verified'}
            elseif ($transcript -match 'Unable to checkout a license|Invalid license environment') {'license_unavailable'}
            else {'simulation_unverified'}
        [pscustomobject]@{ Attempt=$attempt; Status=$status; Compiled=$true; ExitCode=$exitCode
            Count=$(if ($status -eq 'verified') {5}); Transcript=(Join-Path $directory.FullName 'simulation.log') }
    }
    finally { Pop-Location }
}
ConvertTo-Json -InputObject @($results) -Depth 3
