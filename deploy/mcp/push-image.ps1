param(
    [string]$Tag,
    [string]$Username,
    [SecureString]$Password,
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"

### Builds the Dockhand MCP server image and pushes it to the private registry, tagged with the git commit and "latest".
### Credentials: pass -Username / -Password, or set REGISTRY_USERNAME / REGISTRY_PASSWORD, or you will be prompted.
# .\deploy\mcp\push-image.ps1
# .\deploy\mcp\push-image.ps1 -Tag 1.4.0
# .\deploy\mcp\push-image.ps1 -SkipBuild

$registry = "dockerregistry.beluggaservices.com"

### Docker image names must be lower case. The repository matches the image: entry in docker-compose.yml.
$localImage = "dockhand-mcp:local"
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot "../..")).Path
$dockerfile = Join-Path $repositoryRoot "src/DockhandCLI.Mcp/Dockerfile"
$repository = "$registry/dockhand-mcp"

if (-not $Tag) {
    $Tag = (git rev-parse --short HEAD).Trim()

    if ($LASTEXITCODE -ne 0 -or -not $Tag) {
        throw "Could not determine the git commit for the image tag. Pass -Tag explicitly."
    }

    if (git status --porcelain) {
        Write-Host "Warning: the working tree has uncommitted changes, so tag $Tag doesn't match what is built." -ForegroundColor Yellow
    }
}

if (-not $Username) { $Username = $env:REGISTRY_USERNAME }
if (-not $Username) { $Username = Read-Host "Registry username" }

if (-not $Password -and $env:REGISTRY_PASSWORD) {
    $Password = ConvertTo-SecureString $env:REGISTRY_PASSWORD -AsPlainText -Force
}
if (-not $Password) { $Password = Read-Host "Registry password" -AsSecureString }

if (-not $SkipBuild) {
    Write-Host "Building $localImage locally..." -ForegroundColor Yellow

    # The build context is the repository root: the image needs Core and Infrastructure too.
    docker build `
        -t $localImage `
        -f $dockerfile `
        $repositoryRoot

    if ($LASTEXITCODE -ne 0) {
        throw "Local Docker build failed."
    }
}

Write-Host "Tagging $localImage as $repository`:$Tag and $repository`:latest..." -ForegroundColor Cyan

foreach ($t in @($Tag, "latest")) {
    docker tag $localImage "$repository`:$t"

    if ($LASTEXITCODE -ne 0) {
        throw "Docker tag failed for $repository`:$t."
    }
}

Write-Host "Logging in to $registry as $Username..." -ForegroundColor Cyan

### The password goes via stdin so it never appears on the command line or in the process list.

$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Password)

try {
    $plainPassword = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
    $plainPassword | docker login $registry -u $Username --password-stdin
}
finally {
    $plainPassword = $null
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
}

if ($LASTEXITCODE -ne 0) {
    throw "Registry login failed."
}

try {
    foreach ($t in @($Tag, "latest")) {
        Write-Host "Pushing $repository`:$t..." -ForegroundColor Green

        docker push "$repository`:$t"

        if ($LASTEXITCODE -ne 0) {
            throw "Docker push failed for $repository`:$t."
        }
    }
}
finally {
    docker logout $registry | Out-Null
}

Write-Host "Push successful!" -ForegroundColor Green
Write-Host "  $repository`:$Tag"
Write-Host "  $repository`:latest"
