<#
.SYNOPSIS
  Creates (idempotently) the Entra ID app registrations for Enterprise Integration Hub.

.DESCRIPTION
  - "EIH API": exposes the scopes orders.read/write and customers.read/write and the
    app roles Administrator, Operator, Viewer and Auditor.
  - "EIH SPA": the Angular client (Authorization Code + PKCE), granted the API scopes.

  - Requires an app role assignment to get a token for the API, assigns the signed-in user the
    Administrator role, and marks the write scopes as admin-consent.

  Requires the Azure CLI, signed in to the target tenant:  az login --tenant <tenantId>

  After it runs, set EntraId:Audience in the services to the printed API client ID.
  v2 access tokens carry the API client ID (not the api:// URI) in the 'aud' claim.
  Scope and role IDs below are fixed so re-running the script updates in place.
#>
param(
    [string]$TenantId = 'a8488db2-1a5b-405e-9119-e0316128b224',
    [string]$ApiName = 'EIH API',
    [string]$SpaName = 'EIH SPA',
    [string]$IdentifierUri = 'api://enterprise-integration-hub',
    [string[]]$SpaRedirectUris = @('http://localhost:4200')
)

$ErrorActionPreference = 'Stop'
$graph = 'https://graph.microsoft.com/v1.0'

$scopes = @(
    @{ id = '0dd1d098-5bd8-4fb8-806a-20e50ec72860'; value = 'orders.read';     text = 'Read orders'; type = 'User' },
    @{ id = 'db780562-fd61-4098-865f-23db3549d744'; value = 'orders.write';    text = 'Create and update orders'; type = 'Admin' },
    @{ id = '7d140879-75a8-49b2-b8f6-352787471537'; value = 'customers.read';  text = 'Read customers'; type = 'User' },
    @{ id = '00a1d685-2357-4fff-baf9-07f25035ffdd'; value = 'customers.write'; text = 'Create and update customers'; type = 'Admin' }
)
$roles = @(
    @{ id = '3142f065-ed58-49f9-99b0-5950f145b01c'; value = 'Administrator'; text = 'Full administrative access' },
    @{ id = '2d127c9d-0e5d-4252-8039-f0d85125ce38'; value = 'Operator';      text = 'Operate integrations and orders' },
    @{ id = '2827fc85-e9be-42fb-bbb1-2ad4ffa08b71'; value = 'Viewer';        text = 'Read-only access' },
    @{ id = 'b065391c-f8fd-4796-8335-c2cd5b17f104'; value = 'Auditor';       text = 'Read audit logs' }
)

function Get-AppByName([string]$name) {
    az ad app list --display-name $name --query '[0]' -o json | ConvertFrom-Json
}

function Invoke-Graph([string]$method, [string]$uri, $body) {
    $file = New-TemporaryFile
    try {
        $body | ConvertTo-Json -Depth 10 | Set-Content -Path $file -Encoding utf8
        az rest --method $method --uri $uri --headers 'Content-Type=application/json' --body "@$file" -o json | ConvertFrom-Json
    }
    finally {
        Remove-Item $file -ErrorAction SilentlyContinue
    }
}

$apiBody = @{
    displayName    = $ApiName
    signInAudience = 'AzureADMyOrg'
    identifierUris = @($IdentifierUri)
    api            = @{
        requestedAccessTokenVersion = 2
        oauth2PermissionScopes      = @($scopes | ForEach-Object {
            @{
                id                      = $_.id
                value                   = $_.value
                type                    = $_.type
                isEnabled               = $true
                adminConsentDisplayName = $_.text
                adminConsentDescription = $_.text
                userConsentDisplayName  = $_.text
                userConsentDescription  = $_.text
            }
        })
    }
    appRoles       = @($roles | ForEach-Object {
        @{
            id                 = $_.id
            value              = $_.value
            displayName        = $_.value
            description        = $_.text
            allowedMemberTypes = @('User')
            isEnabled          = $true
        }
    })
}

$api = Get-AppByName $ApiName
if (-not $api) {
    $api = Invoke-Graph POST "$graph/applications" $apiBody
    az ad sp create --id $api.appId | Out-Null
}
else {
    Invoke-Graph PATCH "$graph/applications/$($api.id)" $apiBody | Out-Null
}

$spaBody = @{
    displayName            = $SpaName
    signInAudience         = 'AzureADMyOrg'
    spa                    = @{ redirectUris = @($SpaRedirectUris) }
    requiredResourceAccess = @(@{
        resourceAppId  = $api.appId
        resourceAccess = @($scopes | ForEach-Object { @{ id = $_.id; type = 'Scope' } })
    })
}

$spa = Get-AppByName $SpaName
if (-not $spa) {
    $spa = Invoke-Graph POST "$graph/applications" $spaBody
    az ad sp create --id $spa.appId | Out-Null
}
else {
    Invoke-Graph PATCH "$graph/applications/$($spa.id)" $spaBody | Out-Null
}

# Roles are the real access control: scopes alone must not grant access (see Hub.Common.Security.RolePolicy).
# Require an app role assignment before Entra issues a token for the API...
$apiSpId = az ad sp show --id $api.appId --query id -o tsv
az ad sp update --id $apiSpId --set appRoleAssignmentRequired=true | Out-Null

# ...and make sure the person running this script keeps access (idempotent).
$me = az ad signed-in-user show --query id -o tsv
$assignments = az rest --method GET --uri "$graph/servicePrincipals/$apiSpId/appRoleAssignedTo" --query 'value' -o json | ConvertFrom-Json
$adminRoleId = ($roles | Where-Object { $_.value -eq 'Administrator' }).id
if (-not ($assignments | Where-Object { $_.principalId -eq $me -and $_.appRoleId -eq $adminRoleId })) {
    Invoke-Graph POST "$graph/servicePrincipals/$apiSpId/appRoleAssignedTo" @{
        principalId = $me
        resourceId  = $apiSpId
        appRoleId   = $adminRoleId
    } | Out-Null
    Write-Host 'Assigned the signed-in user the Administrator role.'
}

# The write scopes are admin-consent only; grant them to the SPA (needs an admin).
try {
    az ad app permission admin-consent --id $spa.appId 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'consent failed' }
}
catch {
    Write-Warning "Could not grant admin consent. A tenant admin must run: az ad app permission admin-consent --id $($spa.appId)"
}

Write-Host ''
Write-Host "Tenant ID            : $TenantId"
Write-Host "API client ID        : $($api.appId)   -> EntraId:Audience (services) and APIM named value entra-api-audience"
Write-Host "SPA client ID        : $($spa.appId)   -> Angular MSAL clientId"
Write-Host "Angular scopes       : $(($scopes | ForEach-Object { "$IdentifierUri/$($_.value)" }) -join ', ')"
Write-Host 'Role assignment is REQUIRED: users without a role cannot get a token. Assign roles in Entra ID > Enterprise applications > EIH API > Users and groups.'
Write-Host 'Roles: Administrator/Operator read+write, Viewer read-only, Auditor no order or customer access.'
