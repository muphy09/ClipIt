@echo off
setlocal
cd /d "%~dp0"
echo Select this PC's home network IPv4 address. Press Enter for this PC only.
powershell -NoProfile -Command "Get-NetIPConfiguration | Where-Object IPv4DefaultGateway | Select-Object InterfaceAlias,IPv4Address"
set "CLIPIT_BIND=127.0.0.1"
set /p "CLIPIT_BIND=IPv4 address [127.0.0.1]: "
powershell -NoProfile -Command "if ($env:CLIPIT_BIND -notmatch '^(127\.0\.0\.1|192\.168\.\d+\.\d+|10\.\d+\.\d+\.\d+|172\.(1[6-9]|2[0-9]|3[01])\.\d+\.\d+)$') { exit 1 }"
if errorlevel 1 goto invalid
docker compose up -d --build
if errorlevel 1 goto done
powershell -NoProfile -Command "for ($i=0;$i -lt 30;$i++) { try { if ((Invoke-RestMethod ('http://' + $env:CLIPIT_BIND + ':5050/health') -TimeoutSec 2) -eq 'ClipIt Groups') { Write-Host ('Server: http://' + $env:CLIPIT_BIND + ':5050'); if (Test-Path data/creator.pub) { Write-Host 'Creator public key installed.' } else { Write-Host 'Group creation disabled. Install data/creator.pub to enable it.' }; exit } } catch {}; Start-Sleep 1 }; docker compose logs --tail 20"
goto done
:invalid
echo Enter a private IPv4 address from the list above.
:done
pause
