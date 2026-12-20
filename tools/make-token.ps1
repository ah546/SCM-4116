param(
    [ValidateSet("admin", "user")] [string]$Role = "user",
    [string]$Subject = "demo-user",
    [int]$Minutes = 60,
    [string]$Issuer = "scm-4116-auth",
    [string]$Audience = "scm-4116-loan-api",
    [string]$Secret = $env:JWT_SECRET
)

if (-not $Secret) {
    Write-Error "Set JWT_SECRET first (or pass -Secret)."
    exit 1
}

function ConvertTo-Base64Url([byte[]]$bytes) {
    [Convert]::ToBase64String($bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

$now = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
$header = @{ alg = "HS256"; typ = "JWT" } | ConvertTo-Json -Compress
$payload = @{
    sub  = $Subject
    role = $Role
    iss  = $Issuer
    aud  = $Audience
    iat  = $now
    exp  = $now + ($Minutes * 60)
} | ConvertTo-Json -Compress

$h = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($header))
$p = ConvertTo-Base64Url ([Text.Encoding]::UTF8.GetBytes($payload))
$hmac = [System.Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes($Secret))
$sig = ConvertTo-Base64Url ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes("$h.$p")))

"$h.$p.$sig"
