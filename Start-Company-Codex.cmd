@echo off
setlocal EnableExtensions DisableDelayedExpansion

rem Use the same registered application entry as the Windows Start menu.
start "" "%SystemRoot%\explorer.exe" "shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App"
exit /b %errorlevel%
