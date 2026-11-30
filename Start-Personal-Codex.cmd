@echo off
setlocal EnableExtensions DisableDelayedExpansion

if not defined LOCALAPPDATA (
    >&2 echo The current Windows user's local application data directory is unavailable.
    exit /b 1
)

set "GPT_DIVIDE_ALIAS=%LOCALAPPDATA%\Microsoft\WindowsApps\chatgpt-desktop.exe"
set "GPT_DIVIDE_PROFILE=%LOCALAPPDATA%\GPT-Divide\Personal"
if not exist "%GPT_DIVIDE_ALIAS%" (
    >&2 echo The registered ChatGPT desktop execution alias could not be opened.
    exit /b 1
)

rem A launch from another Codex terminal may inherit that instance's runtime and session settings.
for %%G in (CMA_ CODEX_ ELECTRON_) do (
    for /f "tokens=1 delims==" %%K in ('set %%G 2^>nul') do set "%%K="
)
set "OPENAI_API_KEY="
set "OPENAI_BASE_URL="

rem The window profile and CODEX_HOME protect different parts of the account's local state.
set "CODEX_HOME=%GPT_DIVIDE_PROFILE%\codex"
set "CODEX_ELECTRON_USER_DATA_PATH=%GPT_DIVIDE_PROFILE%\window"
set "CODEX_SPARKLE_ENABLED=false"

if not exist "%CODEX_HOME%\." mkdir "%CODEX_HOME%"
if not exist "%CODEX_ELECTRON_USER_DATA_PATH%\." mkdir "%CODEX_ELECTRON_USER_DATA_PATH%"
if not exist "%CODEX_HOME%\." exit /b 1
if not exist "%CODEX_ELECTRON_USER_DATA_PATH%\." exit /b 1

cd /d "%USERPROFILE%" || exit /b 1
start "" "%GPT_DIVIDE_ALIAS%" "--user-data-dir=%CODEX_ELECTRON_USER_DATA_PATH%"
exit /b %errorlevel%
