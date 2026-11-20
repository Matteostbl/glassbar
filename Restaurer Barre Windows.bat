@echo off
taskkill /IM GlassBar.Host.exe /F >nul 2>&1
"C:\Users\matte\.gemini\antigravity\scratch\GlassBar\src\GlassBar.Watchdog\bin\Debug\net10.0-windows10.0.22621.0\win-x64\GlassBar.Watchdog.exe" 0 0
