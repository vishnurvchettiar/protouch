$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'ClinicApp\ClinicApp.csproj'
$sqlitePath = Join-Path $repoRoot 'ClinicApp\Data\app.db'

if (-not (Test-Path -LiteralPath $sqlitePath)) {
    throw "SQLite source database was not found at '$sqlitePath'."
}

$priorMongoUri = $env:MONGODB_URI
$secureMongoUri = $null
$mongoUriPointer = [IntPtr]::Zero

try {
    if ([string]::IsNullOrWhiteSpace($priorMongoUri)) {
        $secureMongoUri = Read-Host 'Paste the Atlas mongodb+srv URI (input is hidden and will not be saved)' -AsSecureString
        $mongoUriPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secureMongoUri)
        $env:MONGODB_URI = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($mongoUriPointer)
    }

    $output = & dotnet run --project $project -- --migrate-sqlite $sqlitePath 2>&1
    $exitCode = $LASTEXITCODE

    if ($exitCode -eq 0) {
        $summary = $output | Where-Object { $_ -match '^MongoDB migration completed\.' }
        if ($summary) { $summary | ForEach-Object { Write-Output $_ } }
        else { Write-Output 'SQLite import completed successfully.' }
    }
    else {
        Write-Output 'SQLite import failed. Detailed output is withheld here to avoid exposing connection credentials; share the error after removing secrets if you need help.'
        exit $exitCode
    }
}
finally {
    if ($null -ne $priorMongoUri) { $env:MONGODB_URI = $priorMongoUri }
    else { Remove-Item Env:MONGODB_URI -ErrorAction SilentlyContinue }
    if ($mongoUriPointer -ne [IntPtr]::Zero) {
        [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($mongoUriPointer)
    }
    if ($null -ne $secureMongoUri) { $secureMongoUri.Dispose() }
}
