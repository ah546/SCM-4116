param(
    [string]$Base = "http://localhost:5117",
    [string]$WsUrl = "ws://localhost:5117/ws",
    [switch]$SkipGrpcFailure,
    [switch]$NoTranscript
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$tokenScript = Join-Path $root "tools\make-token.ps1"
$evidenceDir = Join-Path $root "evidence"
New-Item -ItemType Directory -Force -Path $evidenceDir | Out-Null

if (-not $env:JWT_SECRET) {
    Write-Host 'Set $env:JWT_SECRET first (same value used by LoanService).' -ForegroundColor Red
    exit 1
}

if (-not $NoTranscript) {
    $stamp = Get-Date -Format "yyyyMMdd-HHmmss"
    Start-Transcript -Path (Join-Path $evidenceDir "tests-$stamp.txt") | Out-Null
}

Add-Type -AssemblyName System.Net.Http
$http = [System.Net.Http.HttpClient]::new()
$http.Timeout = [TimeSpan]::FromSeconds(30)
$script:pass = 0
$script:fail = 0

function Check([string]$name, [bool]$condition, [string]$detail = "") {
    if ($condition) { $script:pass++; Write-Host "[PASS] $name" -ForegroundColor Green }
    else { $script:fail++; Write-Host "[FAIL] $name $detail" -ForegroundColor Red }
}

function Api([string]$method, [string]$path, [string]$token = "", [string]$body = "") {
    $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::new($method), "$Base$path")
    if ($token) { $req.Headers.Authorization = [System.Net.Http.Headers.AuthenticationHeaderValue]::new("Bearer", $token) }
    if ($body) { $req.Content = [System.Net.Http.StringContent]::new($body, [Text.Encoding]::UTF8, "application/json") }
    $res = $http.SendAsync($req).GetAwaiter().GetResult()
    $text = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    [PSCustomObject]@{ Status = [int]$res.StatusCode; Body = $text }
}

$soapTemplate = '<soapenv:Envelope xmlns:soapenv="http://schemas.xmlsoap.org/soap/envelope/" xmlns:lib="http://scm4116.example.com/library"><soapenv:Body><lib:GetAvailabilityRequest><lib:ResourceId>{0}</lib:ResourceId></lib:GetAvailabilityRequest></soapenv:Body></soapenv:Envelope>'

function Soap([string]$xml) {
    $req = [System.Net.Http.HttpRequestMessage]::new([System.Net.Http.HttpMethod]::Post, "$Base/soap/availability")
    $req.Headers.Add("SOAPAction", "http://scm4116.example.com/library/GetAvailability")
    $req.Content = [System.Net.Http.StringContent]::new($xml, [Text.Encoding]::UTF8, "text/xml")
    $res = $http.SendAsync($req).GetAwaiter().GetResult()
    [PSCustomObject]@{ Status = [int]$res.StatusCode; Body = $res.Content.ReadAsStringAsync().GetAwaiter().GetResult() }
}

function Avail([string]$res) {
    $r = Api "GET" "/api/resources/$res/availability" $user
    if ($r.Status -ne 200) { return -1 }
    return [int]($r.Body | ConvertFrom-Json).available
}

function NewLoan([string]$borrower, [string]$res, [int]$qty, [string]$token = $user) {
    Api "POST" "/api/loans" $token ('{{"borrowerId":"{0}","resourceId":"{1}","quantity":{2}}}' -f $borrower, $res, $qty)
}

function LoanCount {
    $r = Api "GET" "/api/loans" $admin
    return ([regex]::Matches($r.Body, '"id"')).Count
}

function WsConnect([string]$token) {
    $ws = [System.Net.WebSockets.ClientWebSocket]::new()
    if ($token) { $ws.Options.SetRequestHeader("Authorization", "Bearer $token") }
    $cts = [System.Threading.CancellationTokenSource]::new(8000)
    try {
        $ws.ConnectAsync([Uri]$WsUrl, $cts.Token).GetAwaiter().GetResult() | Out-Null | Out-Null
        return $ws
    } catch { return $null }
}

function WsSend($ws, [string]$text) {
    $seg = [ArraySegment[byte]]::new([Text.Encoding]::UTF8.GetBytes($text))
    $ws.SendAsync($seg, [System.Net.WebSockets.WebSocketMessageType]::Text, $true, [System.Threading.CancellationToken]::None).GetAwaiter().GetResult() | Out-Null | Out-Null
}

function WsReceive($ws, [int]$timeoutMs = 4000) {
    $buf = New-Object byte[] 8192
    $cts = [System.Threading.CancellationTokenSource]::new($timeoutMs)
    try {
        $res = $ws.ReceiveAsync([ArraySegment[byte]]::new($buf), $cts.Token).GetAwaiter().GetResult()
        return [Text.Encoding]::UTF8.GetString($buf, 0, $res.Count)
    } catch { return $null }
}

$admin = & $tokenScript -Role admin
$user = & $tokenScript -Role user

try {
    Write-Host "`n== Setup ==" -ForegroundColor Cyan
    $r = Api "POST" "/api/reset" $admin
    Check "Reset to initial state (admin) -> 200" ($r.Status -eq 200) "status=$($r.Status)"
    Check "R1 initial availability is 4136" ((Avail "4116-R1") -eq 4136)
    Check "R2 initial availability is 4141" ((Avail "4116-R2") -eq 4141)
    Check "R3 initial availability is 4146" ((Avail "4116-R3") -eq 4146)

    Write-Host "`n== JWT security ==" -ForegroundColor Cyan
    $expired = & $tokenScript -Role admin -Minutes -5
    $badSig = & $tokenScript -Role admin -Secret "a-completely-different-secret-value-0123456789"
    $badIss = & $tokenScript -Role admin -Issuer "evil-issuer"
    $badAud = & $tokenScript -Role admin -Audience "other-api"
    $anyBody = '{"borrowerId":"b","resourceId":"4116-R1","quantity":1}'
    Check "Missing token -> 401" ((Api "GET" "/api/loans").Status -eq 401)
    Check "Malformed token -> 401" ((Api "GET" "/api/loans" "abc.def.ghi").Status -eq 401)
    Check "Expired token -> 401" ((Api "GET" "/api/loans" $expired).Status -eq 401)
    Check "Wrong signature -> 401" ((Api "GET" "/api/loans" $badSig).Status -eq 401)
    Check "Wrong issuer -> 401" ((Api "GET" "/api/loans" $badIss).Status -eq 401)
    Check "Wrong audience -> 401" ((Api "GET" "/api/loans" $badAud).Status -eq 401)
    Check "Valid user token can read -> 200" ((Api "GET" "/api/loans" $user).Status -eq 200)
    Check "Valid user token PUT -> 403" ((Api "PUT" "/api/loans/x" $user $anyBody).Status -eq 403)
    Check "Valid user token DELETE -> 403" ((Api "DELETE" "/api/loans/x" $user).Status -eq 403)
    Check "Valid user token reset -> 403" ((Api "POST" "/api/reset" $user).Status -eq 403)
    Check "Admin PUT passes authorization (404 unknown id)" ((Api "PUT" "/api/loans/x" $admin $anyBody).Status -eq 404)
    Check "Admin DELETE passes authorization (404 unknown id)" ((Api "DELETE" "/api/loans/x" $admin).Status -eq 404)

    Write-Host "`n== REST CRUD ==" -ForegroundColor Cyan
    $before = Avail "4116-R1"
    $r = NewLoan "crud-1" "4116-R1" 2
    Check "POST create loan -> 201" ($r.Status -eq 201) "status=$($r.Status) body=$($r.Body)"
    $loan = $r.Body | ConvertFrom-Json
    Check "Create reserved 2 copies in CopyService" ((Avail "4116-R1") -eq ($before - 2))
    Check "GET by id -> 200" ((Api "GET" "/api/loans/$($loan.id)" $user).Status -eq 200)
    Check "GET unknown id -> 404" ((Api "GET" "/api/loans/does-not-exist" $user).Status -eq 404)
    $r = Api "PUT" "/api/loans/$($loan.id)" $admin '{"borrowerId":"crud-1","resourceId":"4116-R1","quantity":3}'
    Check "PUT quantity 2 -> 3 (admin) -> 200" ($r.Status -eq 200)
    Check "Update adjusted CopyService" ((Avail "4116-R1") -eq ($before - 3))
    $r = Api "DELETE" "/api/loans/$($loan.id)" $admin
    Check "DELETE cancel (admin) -> 200" ($r.Status -eq 200)
    Check "Cancel released the copies" ((Avail "4116-R1") -eq $before)
    $r = Api "DELETE" "/api/loans/$($loan.id)" $admin
    Check "Duplicate DELETE -> 400" ($r.Status -eq 400)
    Check "Duplicate DELETE did not change availability" ((Avail "4116-R1") -eq $before)
    $r = Api "PUT" "/api/loans/$($loan.id)" $admin '{"borrowerId":"crud-1","resourceId":"4116-R1","quantity":1}'
    Check "PUT on cancelled loan -> 400" ($r.Status -eq 400)
    Check "Availability unchanged after rejected PUT" ((Avail "4116-R1") -eq $before)

    Write-Host "`n== Business rule boundaries (max 3 active copies per borrower) ==" -ForegroundColor Cyan
    $before = Avail "4116-R1"
    $r = NewLoan "rule-1" "4116-R1" 3
    Check "Exactly 3 copies is allowed -> 201" ($r.Status -eq 201)
    Check "4th copy for the same borrower -> 400" ((NewLoan "rule-1" "4116-R1" 1).Status -eq 400)
    Check "4th copy on another resource -> 400" ((NewLoan "rule-1" "4116-R2" 1).Status -eq 400)
    Check "Rejected requests left R1 unchanged" ((Avail "4116-R1") -eq ($before - 3))
    Check "Rejected requests left R2 unchanged" ((Avail "4116-R2") -eq 4141)
    Check "Quantity 4 in one request -> 400" ((NewLoan "rule-2" "4116-R1" 4).Status -eq 400)
    Check "Quantity 0 -> 400" ((NewLoan "rule-2" "4116-R1" 0).Status -eq 400)
    Check "Negative quantity -> 400" ((NewLoan "rule-2" "4116-R1" -1).Status -eq 400)
    Check "Empty borrower -> 400" ((NewLoan "" "4116-R1" 1).Status -eq 400)
    Check "Invalid resource -> 400" ((NewLoan "rule-2" "BAD-ID" 1).Status -eq 400)
    Check "Invalid requests left R1 unchanged" ((Avail "4116-R1") -eq ($before - 3))
    $a = (NewLoan "rule-3" "4116-R1" 1).Body | ConvertFrom-Json
    $b = (NewLoan "rule-3" "4116-R2" 1).Body | ConvertFrom-Json
    $mid = Avail "4116-R1"
    $r = Api "PUT" "/api/loans/$($a.id)" $admin '{"borrowerId":"rule-3","resourceId":"4116-R1","quantity":3}'
    Check "PUT that would exceed 3 total copies -> 400" ($r.Status -eq 400)
    Check "Rejected PUT left availability unchanged" ((Avail "4116-R1") -eq $mid)

    Write-Host "`n== Insufficient capacity ==" -ForegroundColor Cyan
    Api "POST" "/api/reset" $admin | Out-Null
    $cap = Avail "4116-R1"
    $full = [int][math]::Floor($cap / 3)
    $ok = $true
    for ($i = 1; $i -le $full; $i++) {
        $r = NewLoan "cap-$i" "4116-R1" 3
        if ($r.Status -ne 201) { $ok = $false; Write-Host "  unexpected status $($r.Status) at borrower $i"; break }
        if ($i % 300 -eq 0) { Write-Host "  ... $i borrowers booked" }
    }
    Check "Filled R1 with $full borrowers x 3 copies" $ok
    $rest = $cap % 3
    if ($rest -gt 0) {
        $r = NewLoan "cap-last" "4116-R1" $rest
        Check "Last partial booking ($rest copies) -> 201" ($r.Status -eq 201)
    }
    Check "R1 availability is now 0" ((Avail "4116-R1") -eq 0)
    $loansBefore = LoanCount
    $r = NewLoan "cap-over" "4116-R1" 1
    Check "Request beyond capacity -> 409" ($r.Status -eq 409) "status=$($r.Status)"
    Check "Rejected request left availability at 0" ((Avail "4116-R1") -eq 0)
    Check "Rejected request did not create a loan" ((LoanCount) -eq $loansBefore)

    Write-Host "`n== SOAP ==" -ForegroundColor Cyan
    Api "POST" "/api/reset" $admin | Out-Null
    $wsdl = Api "GET" "/soap/availability?wsdl"
    Check "WSDL is published -> 200" (($wsdl.Status -eq 200) -and ($wsdl.Body -match "wsdl:definitions"))
    $s1 = Soap ($soapTemplate -f "4116-R1")
    Check "SOAP availability (valid) -> 200" ($s1.Status -eq 200)
    Check "SOAP reports 4136 available" ($s1.Body -match "<lib:Available>4136</lib:Available>")
    NewLoan "soap-1" "4116-R1" 1 | Out-Null
    $s2 = Soap ($soapTemplate -f "4116-R1")
    Check "SOAP reflects the REST booking (4135)" ($s2.Body -match "<lib:Available>4135</lib:Available>")
    $s3 = Soap ($soapTemplate -f "BAD-ID")
    Check "SOAP Fault for invalid resource (500, Client)" (($s3.Status -eq 500) -and ($s3.Body -match "<faultcode>soapenv:Client</faultcode>") -and ($s3.Body -match "Invalid resource ID"))
    $s4 = Soap "<not-xml"
    Check "SOAP Fault for malformed XML" (($s4.Status -eq 500) -and ($s4.Body -match "Fault"))

    Write-Host "`n== WebSocket ==" -ForegroundColor Cyan
    Api "POST" "/api/reset" $admin | Out-Null
    $wsNo = WsConnect ""
    Check "Handshake without token is rejected" ($null -eq $wsNo)
    $wsBad = WsConnect $expired
    Check "Handshake with expired token is rejected" ($null -eq $wsBad)
    $ws = WsConnect $user
    Check "Handshake with valid token succeeds" ($null -ne $ws)
    WsSend $ws '{"action":"subscribe","resourceId":"BAD-ID"}'
    $m = WsReceive $ws
    Check "Subscribe to invalid resource -> error" ($m -match '"type":"error"')
    WsSend $ws 'not json'
    $m = WsReceive $ws
    Check "Invalid JSON -> error message" ($m -match '"type":"error"')
    WsSend $ws '{"action":"subscribe","resourceId":"4116-R1"}'
    $m = WsReceive $ws
    Check "Subscribe to 4116-R1 -> acknowledged" ($m -match '"type":"subscribed"')

    $r = NewLoan "ws-1" "4116-R1" 1
    $wsLoan = $r.Body | ConvertFrom-Json
    $m = WsReceive $ws
    $ev = if ($m) { $m | ConvertFrom-Json } else { $null }
    Check "REST create -> loan.created event" ($ev -and $ev.eventType -eq "loan.created")
    Check "Event has transactionId, resourceId and remainingCapacity 4135" ($ev -and $ev.transactionId -eq $wsLoan.id -and $ev.resourceId -eq "4116-R1" -and $ev.remainingCapacity -eq 4135)

    Api "PUT" "/api/loans/$($wsLoan.id)" $admin '{"borrowerId":"ws-1","resourceId":"4116-R1","quantity":2}' | Out-Null
    $m = WsReceive $ws
    $ev = if ($m) { $m | ConvertFrom-Json } else { $null }
    Check "REST update -> loan.updated event (remaining 4134)" ($ev -and $ev.eventType -eq "loan.updated" -and $ev.transactionId -eq $wsLoan.id -and $ev.remainingCapacity -eq 4134)

    Api "DELETE" "/api/loans/$($wsLoan.id)" $admin | Out-Null
    $m = WsReceive $ws
    $ev = if ($m) { $m | ConvertFrom-Json } else { $null }
    Check "REST cancel -> loan.cancelled event (remaining 4136)" ($ev -and $ev.eventType -eq "loan.cancelled" -and $ev.transactionId -eq $wsLoan.id -and $ev.remainingCapacity -eq 4136)

    NewLoan "ws-2" "4116-R2" 1 | Out-Null
    $m = WsReceive $ws 1500
    Check "No event for a resource the client did not subscribe to" ($null -eq $m)
    try { $ws.Dispose() } catch { }

    if (-not $SkipGrpcFailure) {
        Write-Host "`n== gRPC failure (CopyService down) ==" -ForegroundColor Cyan
        Api "POST" "/api/reset" $admin | Out-Null
        $keep = (NewLoan "down-1" "4116-R1" 1).Body | ConvertFrom-Json
        $countBefore = LoanCount
        Write-Host ">>> Stop CopyService now (Ctrl+C in its terminal), then press Enter here." -ForegroundColor Yellow
        Read-Host | Out-Null

        $r = NewLoan "down-2" "4116-R1" 1
        Check "POST while CopyService is down -> 503 (no success)" ($r.Status -eq 503) "status=$($r.Status)"
        Check "Failed POST did not create a loan" ((LoanCount) -eq $countBefore)
        $r = Api "PUT" "/api/loans/$($keep.id)" $admin '{"borrowerId":"down-1","resourceId":"4116-R1","quantity":2}'
        Check "PUT while CopyService is down -> 503" ($r.Status -eq 503) "status=$($r.Status)"
        $r = Api "GET" "/api/loans/$($keep.id)" $user
        Check "Failed PUT left the loan quantity at 1" (($r.Body | ConvertFrom-Json).quantity -eq 1)
        $r = Api "DELETE" "/api/loans/$($keep.id)" $admin
        Check "DELETE while CopyService is down -> 503" ($r.Status -eq 503) "status=$($r.Status)"
        $r = Api "GET" "/api/loans/$($keep.id)" $user
        Check "Failed DELETE left the loan active" (($r.Body | ConvertFrom-Json).active -eq $true)
        $r = Api "GET" "/api/resources/4116-R1/availability" $user
        Check "Availability endpoint -> 503" ($r.Status -eq 503)
        $s = Soap ($soapTemplate -f "4116-R1")
        Check "SOAP Fault (Server) while CopyService is down" (($s.Status -eq 500) -and ($s.Body -match "soapenv:Server"))

        Write-Host ">>> Start CopyService again (dotnet run), wait until it listens, then press Enter here." -ForegroundColor Yellow
        Read-Host | Out-Null
        $r = Api "POST" "/api/reset" $admin
        Check "After recovery reset works -> 200" ($r.Status -eq 200)
        Check "After recovery R1 availability is 4136" ((Avail "4116-R1") -eq 4136)
    }

    Write-Host "`n== Cleanup ==" -ForegroundColor Cyan
    Api "POST" "/api/reset" $admin | Out-Null
    $color = if ($script:fail -eq 0) { "Green" } else { "Red" }
    Write-Host "`nPassed: $($script:pass)   Failed: $($script:fail)" -ForegroundColor $color
}
finally {
    if (-not $NoTranscript) { Stop-Transcript | Out-Null }
}

if ($script:fail -gt 0) { exit 1 } else { exit 0 }


