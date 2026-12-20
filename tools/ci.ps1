param(
    [string]$Namespace = "scm-4116",
    [string]$ClusterName = "scm-4116",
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
    $global:LASTEXITCODE = 0
    & $cmd
    if ($LASTEXITCODE -ne 0) { throw "FAILED: $name (exit $LASTEXITCODE)" }
    Write-Host "OK: $name" -ForegroundColor Green
}

function Wait-Http([string]$url, [int]$tries = 30) {
    for ($i = 0; $i -lt $tries; $i++) {
        try { Invoke-WebRequest -UseBasicParsing $url -TimeoutSec 3 | Out-Null; return $true }
        catch { Start-Sleep -Seconds 2 }
    }
    return $false
}

$code = 1
$p1 = $null; $p2 = $null; $pf = $null
try {
    $sha = (git rev-parse --short HEAD).Trim()
    $subject = (git log -1 --format=%s).Trim()
    $dirty = [bool](git status --porcelain --untracked-files=no)
    $tag = if ($dirty) { "$sha-dirty" } else { $sha }
    Write-Host "Commit: $sha - $subject"
    if ($dirty) { Write-Host "WARNING: uncommitted changes, images are tagged $tag" -ForegroundColor Yellow }
    Write-Host "Image tag: $tag"
    $copyImg = "copy-service-4116:$tag"
    $loanImg = "loan-service-4116:$tag"

    Step "Check Docker and cluster" {
        docker version --format '{{.Server.Version}}'
        if ($LASTEXITCODE -ne 0) { return }
        $ctx = (kubectl config current-context).Trim()
        Write-Host "kubectl context: $ctx"
        if ($ctx -ne "kind-$ClusterName") { throw "Wrong kubectl context '$ctx' (expected kind-$ClusterName)" }
        kubectl get nodes
    }

    Step "Build CopyService" { dotnet build CopyService\CopyService.csproj -c Release }
    Step "Build LoanService" { dotnet build LoanService\LoanService.csproj -c Release }

    Step "Check local ports are free" {
        $busy = Get-NetTCPConnection -State Listen -LocalPort 5117, 5139, 5140 -ErrorAction SilentlyContinue
        if ($busy) { throw "Ports 5117/5139/5140 are in use. Stop other copies of the services (docker ps, dotnet run) first." }
    }

    $copyDir = Join-Path $root "CopyService\bin\Release\net10.0"
    $loanDir = Join-Path $root "LoanService\bin\Release\net10.0"
    $logDir = Join-Path $env:TEMP "scm4116-ci"
    New-Item -ItemType Directory -Force -Path $logDir | Out-Null

    Step "Start services for tests" {
        $script:p1 = Start-Process dotnet -ArgumentList "CopyService.dll" -WorkingDirectory $copyDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logDir\copy.out.log" -RedirectStandardError "$logDir\copy.err.log"
        $env:ASPNETCORE_URLS = "http://localhost:5117"
        $script:p2 = Start-Process dotnet -ArgumentList "LoanService.dll" -WorkingDirectory $loanDir -PassThru -WindowStyle Hidden -RedirectStandardOutput "$logDir\loan.out.log" -RedirectStandardError "$logDir\loan.err.log"
        Remove-Item Env:ASPNETCORE_URLS
        $ok1 = Wait-Http "http://localhost:5139/"
        $ok2 = Wait-Http "http://localhost:5117/"
        if (-not ($ok1 -and $ok2)) {
            Get-Content "$logDir\copy.out.log", "$logDir\copy.err.log", "$logDir\loan.out.log", "$logDir\loan.err.log" -Tail 20 -ErrorAction SilentlyContinue
            throw "Services did not start"
        }
    }

    Step "Run test suite" { & "$root\tests\run-tests.ps1" -SkipGrpcFailure -NoTranscript }

    Step "Stop local services" {
        Stop-Process -Id $script:p1.Id, $script:p2.Id -Force -ErrorAction SilentlyContinue
        $script:p1 = $null; $script:p2 = $null
    }

    Step "Build image CopyService ($copyImg)" { docker build -f CopyService/Dockerfile -t $copyImg . }
    Step "Build image LoanService ($loanImg)" { docker build -f LoanService/Dockerfile -t $loanImg . }
    Step "Load images into kind" { kind load docker-image $copyImg $loanImg --name $ClusterName }

    Step "Namespace and Secret" {
        kubectl apply -f "$K8sDir/namespace.yaml"
        if ($LASTEXITCODE -ne 0) { return }
        kubectl create secret generic scm-4116-secrets --namespace $Namespace --from-literal=JWT_SECRET=$env:JWT_SECRET --dry-run=client -o yaml | kubectl apply -f -
    }

    Step "Deploy to Kubernetes" {
        foreach ($f in "copy-service.yaml", "loan-service.yaml") {
            $text = (Get-Content "$K8sDir\$f" -Raw) -replace '(copy-service-4116|loan-service-4116):1\.0', ('$1:' + $tag)
            $text | kubectl apply -f -
            if ($LASTEXITCODE -ne 0) { return }
        }
    }

    Step "Wait for copy-service" { kubectl rollout status deployment/copy-service -n $Namespace --timeout=180s }
    Step "Wait for loan-service" { kubectl rollout status deployment/loan-service -n $Namespace --timeout=180s }
    Step "Show deployed images" { kubectl get deploy -n $Namespace -o wide }

    Step "Smoke test on the cluster" {
        $busy = Get-NetTCPConnection -State Listen -LocalPort $LocalPort -ErrorAction SilentlyContinue
        if ($busy) { throw "Port $LocalPort is in use (old port-forward?)." }
        $script:pf = Start-Process kubectl -ArgumentList "port-forward -n $Namespace service/loan-service ${LocalPort}:8080" -PassThru -WindowStyle Hidden
        if (-not (Wait-Http "http://localhost:$LocalPort/" 15)) { throw "Port-forward to loan-service failed" }
        $token = & "$root\tools\make-token.ps1" -Role user
        $r = Invoke-RestMethod -Uri "http://localhost:$LocalPort/api/resources/4116-R1/availability" -Headers @{ Authorization = "Bearer $token" }
        Write-Host ("4116-R1 capacity={0} available={1}" -f $r.capacity, $r.available)
        if ($r.capacity -ne 4136) { throw "Unexpected capacity from the cluster" }
        $global:LASTEXITCODE = 0
    }

    Write-Host "`nCI PASSED (commit $sha, images $copyImg and $loanImg)" -ForegroundColor Green
    $code = 0
}
catch {
    Write-Host "`nCI FAILED: $_" -ForegroundColor Red
    $code = 1
}
finally {
    foreach ($p in $p1, $p2, $pf) {
        if ($p) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }
    }
    Stop-Transcript | Out-Null
}
exit $code
