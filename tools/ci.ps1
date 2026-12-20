param(
    [string]$Namespace = "scm-4116",
    [string]$K8sDir = "k8s",
    [int]$LocalPort = 5118
)
$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
if (-not $env:JWT_SECRET) { Write-Host 'Set $env:JWT_SECRET first.' -ForegroundColor Red; exit 1 }

$evidence = Join-Path $root "evidence"
New-Item -ItemType Directory -Force -Path $evidence | Out-Null
Start-Transcript -Path (Join-Path $evidence "ci-$(Get-Date -Format yyyyMMdd-HHmmss).txt") | Out-Null

function Step([string]$name, [scriptblock]$cmd) {
    Write-Host "`n=== $name ===" -ForegroundColor Cyan
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "FAILED: $name (exit $LASTEXITCODE)" }
    Write-Host "OK: $name" -ForegroundColor Green
}

$pf = $null
try {
    Step "Build CopyService"  { dotnet build CopyService\CopyService.csproj -c Release }
    Step "Build LoanService"  { dotnet build LoanService\LoanService.csproj -c Release }
    Step "Docker image CopyService" { docker build -f CopyService\Dockerfile -t copyservice . }
    Step "Docker image LoanService" { docker build -f LoanService\Dockerfile -t loanservice . }
    Step "Deploy to Kubernetes" { kubectl apply -f $K8sDir }
    Step "Restart deployments"  { kubectl rollout restart deployment/copy-service deployment/loan-service -n $Namespace }
    Step "Wait for copy-service" { kubectl rollout status deployment/copy-service -n $Namespace --timeout=180s }
    Step "Wait for loan-service" { kubectl rollout status deployment/loan-service -n $Namespace --timeout=180s }

    $pf = Start-Process kubectl -ArgumentList "port-forward -n $Namespace service/loan-service ${LocalPort}:8080" -PassThru -WindowStyle Hidden
    Start-Sleep -Seconds 8

    Step "Run tests against the cluster" {
        & "$root\tests\run-tests.ps1" -Base "http://localhost:$LocalPort" -WsUrl "ws://localhost:$LocalPort/ws" -SkipGrpcFailure -NoTranscript
    }
    Write-Host "`nCI PASSED" -ForegroundColor Green
    $code = 0
}
catch {
    Write-Host "`nCI FAILED: $_" -ForegroundColor Red
    $code = 1
}
finally {
    if ($pf) { Stop-Process -Id $pf.Id -Force -ErrorAction SilentlyContinue }
    Stop-Transcript | Out-Null
}
exit $code
