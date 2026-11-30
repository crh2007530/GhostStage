# Proteus RC workflow

The adapter launches a private Proteus process on a Windows desktop that is never made active. It uses a process-local virtual cursor for the schematic canvas. Menus, selectors and circuit properties use native control messages. The only two captures on a successful run are the oscilloscope outputs. The worker checks the saved circuit at each checkpoint and rejects waveform captures that lack an input and output trace at the expected period.

The drawing recipe is qualified for Proteus 8.17.37159 with the Chinese interface, the bundled blank project and the canvas geometry declared in `recipe.json`. The worker temporarily uses Proteus software rendering and restores both graphics preferences when it exits. Existing Proteus instances are left alone and prevent this workflow from starting. Python with Pillow must be available to the tray server.

Build the x86 adapter with Zig 0.15.2 and Microsoft Detours revision `1dbd4ea`:

```powershell
./adapters/proteus-rc/Build.ps1 -Zig <zig.exe> -DetoursSource <Detours/src> -Output ./dist/adapters/proteus-rc
```

Use the `proteus_control` MCP tool with `{"action":"run_rc_workflow","rebuild":true}` for a fresh drawing. Leave out `rebuild` to reuse a previously verified schematic and run both frequencies again. Successful drawing steps are stored as `%LOCALAPPDATA%\GhostStage\workflows\proteus-rc.json` and the verified schematic is stored beside them. Each run creates a new Desktop directory with the two native projects, waveform PNGs and a verification receipt.
