# Produce a local Windows x64 candidate from the explicit runtime manifest.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
Add-Type -AssemblyName System.IO.Compression.FileSystem
$version = ([xml](Get-Content DeadlineNotes.csproj -Raw)).Project.PropertyGroup.Version
if ($version -notmatch '^\d+\.\d+\.\d+$' -or $version -ne (Get-Content package.json -Raw | ConvertFrom-Json).version) { throw 'Version mismatch' }
$folder = "DeadlineNotes-$version-win-x64"
$source = (Resolve-Path "dist/$folder").Path
$dest = (New-Item -ItemType Directory -Force "dist/Candidates/$([guid]::NewGuid().ToString('N'))").FullName
$zip = Join-Path $dest "$folder.zip"
$manifest = @(
    'DeadlineNotes.exe', 'DeadlineNotes.dll', 'DeadlineNotes.deps.json', 'DeadlineNotes.runtimeconfig.json',
    'Microsoft.Web.WebView2.Core.dll', 'Microsoft.Web.WebView2.WinForms.dll',
    'runtimes/win-x64/native/WebView2Loader.dll', 'ui/bundle.js', 'ui/index.html', 'ui/icon.png', 'ui/notes.css'
)
if ([Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $source 'DeadlineNotes.dll')).ProductVersion.Split('+')[0] -ne $version) { throw 'Rebuild required' }
$pattern = '-----BEGIN (?:\w+ )*PRIVATE KEY|github_pat_|gh[pousr]_[A-Za-z0-9_]{20,}|AKIA[A-Z0-9]{16}|sk-[\w-]{25,}|xox[baprs]-|AIza[\w-]{30}|https?://[^\s/]+:[^\s/]+@|[A-Z]:[\\/]+Users[\\/]|(?:password|secret|api_key|access_token)["'']?\s*[:=]\s*["''][^"'']{8,}["'']'
$archive = [IO.Compression.ZipFile]::Open($zip,'Create')
try {
    foreach ($name in $manifest) {
        $path = Join-Path $source $name
        if ((Get-Item -LiteralPath $path).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Link in manifest $name" }
        $bytes = [IO.File]::ReadAllBytes($path)
        foreach ($encoding in [Text.Encoding]::ASCII,[Text.Encoding]::Unicode) {
            if ($encoding.GetString($bytes) -match $pattern) { throw "Manual inspection required for $name" }
        }
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $path, $name) | Out-Null
    }
} finally { $archive.Dispose() }
$extracted = Join-Path $dest 'verified'
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $extracted)
if ((Get-ChildItem $extracted -File -Recurse).Count -ne $manifest.Count) { throw 'Unexpected archive contents' }
foreach ($name in $manifest) {
    if ((Get-FileHash (Join-Path $source $name)).Hash -ne (Get-FileHash (Join-Path $extracted $name)).Hash) { throw "Hash mismatch $name" }
}
(Get-FileHash $zip).Hash
$zip
