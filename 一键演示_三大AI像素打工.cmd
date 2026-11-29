@echo off
chcp 65001 >nul
powershell -ExecutionPolicy Bypass -File "%~dp0Demo_ThreeAI_PixelCrew.ps1"
pause
