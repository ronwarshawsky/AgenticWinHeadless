param([string] $InfoPath = '')
if ($InfoPath) { Set-Content -LiteralPath $InfoPath -Value $PID }
Write-Host 'BGDESK_INITIAL_783493'
Start-Sleep -Seconds 5
Write-Host 'BGDESK_UPDATED_783493'
Start-Sleep -Seconds 90
