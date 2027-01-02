#requires -Version 7.4
<#
.SYNOPSIS
    Render 3-layer role-aligned Dot direct-apply instructions and per-role independent Plugins (or pc-file skill paths).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ParametersPath,

    [string]$TemplatePath = (Join-Path $PSScriptRoot '..\templates\dot-direct-apply-in-chat.md'),

    [string]$SkillTemplatePath = (Join-Path $PSScriptRoot '..\templates\dot-direct-skill.md'),

    [string]$DefaultIconPath = (Join-Path $PSScriptRoot '..\templates\dot-plugin-icon.svg'),

    [ValidateSet('plugin', 'pc-file')]
    [string]$ProcedureDelivery = 'plugin',

    [string]$ProcedureRootPath,

    [string[]]$RoleIds,

    [string]$HostNameOverride,

    [string]$RuntimeExeOverride,

    [string]$CatalogPathOverride,

    [string]$ExecutionConfigPathOverride,

    [string]$DataRootOverride,

    [string]$PluginOutDir,

    [string]$PluginZipDir,

    [string]$OutFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression

function Get-OptionalProperty {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name)
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -eq $prop) { return $null }
    return $prop.Value
}

function Require-Property {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Context)
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -eq $prop) {
        throw "Missing required property '$Name' in $Context."
    }
    return $prop.Value
}

function Require-NonEmptyString {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Context)
    $value = Require-Property -Object $Object -Name $Name -Context $Context
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value)) {
        throw "Property '$Name' in $Context must be a non-empty string."
    }
    return $value
}

function Get-OptionalNonEmptyString {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name, [string]$DefaultValue = '')
    $value = Get-OptionalProperty -Object $Object -Name $Name
    if ($null -eq $value) { return $DefaultValue }
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value)) {
        throw "Property '$Name' must be a non-empty string when provided."
    }
    return $value
}

function Get-OptionalArrayProperty {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Context)
    $prop = $Object.PSObject.Properties[$Name]
    if ($null -eq $prop -or $null -eq $prop.Value) { return $null }
    if ($prop.Value -isnot [System.Array]) {
        throw "Property '$Name' in $Context must be an array."
    }
    return ,$prop.Value
}

function Require-Boolean {
    param([Parameter(Mandatory)]$Object, [Parameter(Mandatory)][string]$Name, [Parameter(Mandatory)][string]$Context)
    $value = Require-Property -Object $Object -Name $Name -Context $Context
    if ($value -isnot [bool]) {
        throw "Property '$Name' in $Context must be a boolean."
    }
    return [bool]$value
}

function Escape-PowerShellSingleQuoted {
    param([Parameter(Mandatory)][string]$Value)
    return $Value.Replace("'", "''")
}

function Escape-YamlDoubleQuoted {
    param([Parameter(Mandatory)][string]$Value)
    $normalized = $Value.Replace("`r`n", ' ').Replace("`n", ' ').Replace("`r", ' ').Trim()
    return '"' + $normalized.Replace('\', '\\').Replace('"', '\"') + '"'
}

function Assert-SafeToken {
    param([Parameter(Mandatory)][string]$Value, [Parameter(Mandatory)][string]$Context)
    if ($Value -notmatch '^[a-z0-9][a-z0-9-]*$') {
        throw "$Context must match ^[a-z0-9][a-z0-9-]*`$: '$Value'."
    }
}

function Resolve-RelativeAssetPath {
    param(
        [Parameter(Mandatory)][string]$RawPath,
        [Parameter(Mandatory)][string[]]$SearchBases,
        [Parameter(Mandatory)][string]$Label
    )
    if ([IO.Path]::IsPathRooted($RawPath)) {
        if (Test-Path -LiteralPath $RawPath -PathType Leaf) {
            return (Resolve-Path -LiteralPath $RawPath).Path
        }
        throw "$Label not found: $RawPath"
    }
    foreach ($base in $SearchBases) {
        if ([string]::IsNullOrWhiteSpace($base)) { continue }
        $candidate = Join-Path $base $RawPath
        if (Test-Path -LiteralPath $candidate -PathType Leaf) {
            return (Resolve-Path -LiteralPath $candidate).Path
        }
    }
    throw "$Label '$RawPath' could not be resolved from: $($SearchBases -join ', ')"
}

function Assert-SkillFrontmatter {
    param([Parameter(Mandatory)][string]$Content, [Parameter(Mandatory)][string]$Context)
    $match = [regex]::Match($Content, '(?s)\A---\n(.*?)\n---(?:\n|\z)')
    if (-not $match.Success) {
        throw "Skill file ($Context) must begin with YAML frontmatter (---)."
    }
    $frontmatter = $match.Groups[1].Value
    if ($frontmatter -notmatch '(?m)^name:\s*\S+') {
        throw "Skill file ($Context) frontmatter must define a non-empty 'name'."
    }
    if ($frontmatter -notmatch '(?m)^description:\s*\S+') {
        throw "Skill file ($Context) frontmatter must define a non-empty 'description'."
    }
}

function Resolve-Setting {
    param(
        [string]$OverrideValue,
        [Parameter(Mandatory)]$ParamsObject,
        [Parameter(Mandatory)][string]$PropertyName,
        [switch]$Required
    )
    if (-not [string]::IsNullOrWhiteSpace($OverrideValue)) { return $OverrideValue }
    $val = Get-OptionalProperty -Object $ParamsObject -Name $PropertyName
    if ($null -eq $val -or ($val -is [string] -and [string]::IsNullOrWhiteSpace($val))) {
        if ($Required) {
            throw "Missing required property '$PropertyName' in root."
        }
        return ''
    }
    if ($val -isnot [string]) {
        throw "Property '$PropertyName' in root must be a string."
    }
    return $val
}

function Write-ZipFromEntries {
    param(
        [Parameter(Mandatory)][string]$ZipPath,
        [Parameter(Mandatory)][System.Collections.Specialized.OrderedDictionary]$Entries
    )
    $parent = Split-Path -Parent $ZipPath
    if (-not [string]::IsNullOrWhiteSpace($parent)) {
        [IO.Directory]::CreateDirectory($parent) | Out-Null
    }
    if (Test-Path -LiteralPath $ZipPath -PathType Leaf) {
        Remove-Item -LiteralPath $ZipPath -Force
    }
    $fs = [IO.File]::Open($ZipPath, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
    try {
        $archive = [IO.Compression.ZipArchive]::new($fs, [IO.Compression.ZipArchiveMode]::Create, $false)
        try {
            foreach ($entry in $Entries.GetEnumerator()) {
                $zipEntry = $archive.CreateEntry([string]$entry.Key, [IO.Compression.CompressionLevel]::Optimal)
                $stream = $zipEntry.Open()
                try {
                    [byte[]]$bytes = $entry.Value
                    $stream.Write($bytes, 0, $bytes.Length)
                } finally {
                    $stream.Dispose()
                }
            }
        } finally {
            $archive.Dispose()
        }
    } finally {
        $fs.Dispose()
    }
}

if (!(Test-Path -LiteralPath $ParametersPath -PathType Leaf)) {
    throw "Parameters file not found: $ParametersPath"
}
if (!(Test-Path -LiteralPath $TemplatePath -PathType Leaf)) {
    throw "Template file not found: $TemplatePath"
}
if (!(Test-Path -LiteralPath $SkillTemplatePath -PathType Leaf)) {
    throw "Skill template file not found: $SkillTemplatePath"
}
if (!(Test-Path -LiteralPath $DefaultIconPath -PathType Leaf)) {
    throw "Default icon file not found: $DefaultIconPath"
}

$utf8NoBom = [Text.UTF8Encoding]::new($false)
$paramsFullPath = (Resolve-Path -LiteralPath $ParametersPath).Path
$paramsDir = Split-Path -Parent $paramsFullPath
$harnessRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$consumerRoot = Split-Path -Parent $harnessRoot
$searchBases = @($paramsDir, (Get-Location).Path, $consumerRoot, $harnessRoot)

$applyTemplate = [IO.File]::ReadAllText($TemplatePath, $utf8NoBom).Replace("`r`n", "`n")
$skillTemplate = [IO.File]::ReadAllText($SkillTemplatePath, $utf8NoBom).Replace("`r`n", "`n")
$params = ([IO.File]::ReadAllText($paramsFullPath, $utf8NoBom) | ConvertFrom-Json -ErrorAction Stop)

$applyTitle = Require-NonEmptyString -Object $params -Name 'apply_title' -Context 'root'
$applyNotesNode = Require-Property -Object $params -Name 'apply_notes' -Context 'root'
if ($applyNotesNode -is [System.Array]) {
    $applyNotes = (@($applyNotesNode | ForEach-Object { [string]$_ }) -join "`n")
} elseif ($applyNotesNode -is [string] -and -not [string]::IsNullOrWhiteSpace($applyNotesNode)) {
    $applyNotes = $applyNotesNode
} else {
    throw "Property 'apply_notes' in root must be a non-empty string or array of strings."
}

$defaultAuthor = Get-OptionalNonEmptyString -Object $params -Name 'plugin_author' -DefaultValue 'Plugin Author'
$defaultDeveloper = Get-OptionalNonEmptyString -Object $params -Name 'plugin_developer' -DefaultValue $defaultAuthor
$defaultCategory = Get-OptionalNonEmptyString -Object $params -Name 'plugin_category' -DefaultValue 'Productivity'
$effectiveProcRoot = if (-not [string]::IsNullOrWhiteSpace($ProcedureRootPath)) {
    $ProcedureRootPath
} else {
    $cfgRoot = Get-OptionalNonEmptyString -Object $params -Name 'procedure_root_path' -DefaultValue '<PATH_TO_PROCEDURE_ROOT>'
    $cfgRoot
}

$rawRoles = Get-OptionalArrayProperty -Object $params -Name 'bots' -Context 'root'
if ($null -eq $rawRoles) {
    $rawRoles = Get-OptionalArrayProperty -Object $params -Name 'roles' -Context 'root'
}
if ($null -eq $rawRoles -or $rawRoles.Count -eq 0) {
    throw "Property 'bots' (or 'roles') in root must be a non-empty array."
}
$allRoles = @($rawRoles)

# Validate uniqueness of role IDs and plugin names across the full definition.
$allRoleIdSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$allPluginNameSet = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
$indexedRoles = [System.Collections.Generic.List[object]]::new()
for ($i = 0; $i -lt $allRoles.Count; $i++) {
    $roleObj = $allRoles[$i]
    $ctx = "bots[$i]"
    $idProp = Get-OptionalProperty -Object $roleObj -Name 'bot_id'
    if ($null -eq $idProp) { $idProp = Get-OptionalProperty -Object $roleObj -Name 'role_id' }
    if ($idProp -isnot [string] -or [string]::IsNullOrWhiteSpace($idProp)) {
        throw "Missing non-empty 'bot_id' or 'role_id' in $ctx."
    }
    $roleId = $idProp
    Assert-SafeToken -Value $roleId -Context "$ctx.bot_id"
    if (-not $allRoleIdSet.Add($roleId)) {
        throw "Duplicate role/bot ID '$roleId' in parameters."
    }

    $pluginObj = Get-OptionalProperty -Object $roleObj -Name 'plugin'
    $pluginName = if ($null -ne $pluginObj) {
        Get-OptionalNonEmptyString -Object $pluginObj -Name 'name' -DefaultValue "dot-$roleId"
    } else {
        "dot-$roleId"
    }
    Assert-SafeToken -Value $pluginName -Context "$ctx.plugin.name"
    if (-not $allPluginNameSet.Add($pluginName)) {
        throw "Duplicate plugin.name '$pluginName' in parameters. Each role must use an independent plugin."
    }

    $indexedRoles.Add([PSCustomObject]@{
        Index = $i
        RoleId = $roleId
        PluginName = $pluginName
        Object = $roleObj
    })
}

$requestedRoleIds = @($RoleIds | ForEach-Object { if ($_ -ne $null) { $_ -split ',' } } | ForEach-Object { $_.Trim() } | Where-Object { $_ -ne '' })
$selectedRoles = @(if ($requestedRoleIds.Count -gt 0) {
    $wanted = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rid in $requestedRoleIds) {
        if (-not $allRoleIdSet.Contains($rid)) {
            throw "Unknown role ID passed to -RoleIds: '$rid'."
        }
        [void]$wanted.Add($rid)
    }
    $indexedRoles | Where-Object { $wanted.Contains($_.RoleId) }
} else {
    $indexedRoles
})

$hasDirectRuntime = $false
foreach ($entry in $selectedRoles) {
    $mode = Get-OptionalNonEmptyString -Object $entry.Object -Name 'mode' -DefaultValue 'direct-runtime'
    if ($mode -eq 'direct-runtime') {
        $hasDirectRuntime = $true
    } elseif ($mode -ne 'skill-file') {
        throw "Unsupported mode '$mode' for role '$($entry.RoleId)'. Expected 'direct-runtime' or 'skill-file'."
    }
}

$hostName = Resolve-Setting -OverrideValue $HostNameOverride -ParamsObject $params -PropertyName 'host_name' -Required:$hasDirectRuntime
$runtimeExe = Resolve-Setting -OverrideValue $RuntimeExeOverride -ParamsObject $params -PropertyName 'runtime_exe' -Required:$hasDirectRuntime
$catalogPath = Resolve-Setting -OverrideValue $CatalogPathOverride -ParamsObject $params -PropertyName 'catalog_path' -Required:$hasDirectRuntime
$execConfigPath = Resolve-Setting -OverrideValue $ExecutionConfigPathOverride -ParamsObject $params -PropertyName 'execution_config_path' -Required:$hasDirectRuntime
$dataRoot = Resolve-Setting -OverrideValue $DataRootOverride -ParamsObject $params -PropertyName 'data_root' -Required:$hasDirectRuntime

$mappingRows = [System.Collections.Generic.List[string]]::new()
$mappingRows.Add('| 役割ID（表示名） | 手順の単一正本（必須） | 通常受付の振り分け（必須） | 定期タスク（必須／不要） |')
$mappingRows.Add('| --- | --- | --- | --- |')

$customRuleLines = [System.Collections.Generic.List[string]]::new()
$scheduledBlocks = [System.Collections.Generic.List[string]]::new()
$renderedArtifacts = [System.Collections.Generic.List[object]]::new()

foreach ($entry in $selectedRoles) {
    $roleObj = $entry.Object
    $roleId = $entry.RoleId
    $pluginName = $entry.PluginName
    $ctx = "bots[$($entry.Index)] ($roleId)"
    $displayName = Get-OptionalNonEmptyString -Object $roleObj -Name 'display_name' -DefaultValue $roleId
    $mode = Get-OptionalNonEmptyString -Object $roleObj -Name 'mode' -DefaultValue 'direct-runtime'
    $chatRouting = Require-NonEmptyString -Object $roleObj -Name 'chat_routing' -Context $ctx

    $rawTasks = Get-OptionalArrayProperty -Object $roleObj -Name 'routine_tasks' -Context $ctx
    $tasks = @(if ($null -ne $rawTasks) { $rawTasks })

    $parsedTasks = [System.Collections.Generic.List[object]]::new()
    for ($t = 0; $t -lt $tasks.Count; $t++) {
        $taskObj = $tasks[$t]
        $tCtx = "$ctx.routine_tasks[$t]"
        $taskName = Require-NonEmptyString -Object $taskObj -Name 'task_name' -Context $tCtx
        $schedule = Require-NonEmptyString -Object $taskObj -Name 'schedule' -Context $tCtx
        $targetCondition = Require-NonEmptyString -Object $taskObj -Name 'target_condition' -Context $tCtx
        $matchHint = Get-OptionalNonEmptyString -Object $taskObj -Name 'match_hint' -DefaultValue "既存の「$taskName」"
        $parsedTasks.Add([PSCustomObject]@{
            TaskName = $taskName
            Schedule = $schedule
            TargetCondition = $targetCondition
            MatchHint = $matchHint
        })
    }

    $pluginObj = Get-OptionalProperty -Object $roleObj -Name 'plugin'
    $pluginVersion = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'version' -DefaultValue '0.1.0' } else { '0.1.0' }
    $pluginDesc = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'description' -DefaultValue "$displayName の単一正本手順を提供する独立 Plugin。" } else { "$displayName の単一正本手順を提供する独立 Plugin。" }
    $pluginAuthor = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'author_name' -DefaultValue $defaultAuthor } else { $defaultAuthor }
    $pluginDeveloper = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'developer_name' -DefaultValue $defaultDeveloper } else { $defaultDeveloper }
    $pluginDisplayName = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'display_name' -DefaultValue $displayName } else { $displayName }
    $pluginShortDesc = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'short_description' -DefaultValue $pluginDesc } else { $pluginDesc }
    $pluginLongDesc = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'long_description' -DefaultValue $pluginDesc } else { $pluginDesc }
    $pluginCategory = if ($null -ne $pluginObj) { Get-OptionalNonEmptyString -Object $pluginObj -Name 'category' -DefaultValue $defaultCategory } else { $defaultCategory }
    $rawPrompts = if ($null -ne $pluginObj) { Get-OptionalArrayProperty -Object $pluginObj -Name 'default_prompts' -Context "$ctx.plugin" } else { $null }
    $defaultPrompts = @(if ($null -ne $rawPrompts) { $rawPrompts | ForEach-Object { [string]$_ } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) } })
    $iconSourcePath = if ($null -ne $pluginObj) {
        $customIcon = Get-OptionalProperty -Object $pluginObj -Name 'icon_path'
        if ($customIcon -is [string] -and -not [string]::IsNullOrWhiteSpace($customIcon)) {
            Resolve-RelativeAssetPath -RawPath $customIcon -SearchBases $searchBases -Label "$ctx.plugin.icon_path"
        } else {
            (Resolve-Path -LiteralPath $DefaultIconPath).Path
        }
    } else {
        (Resolve-Path -LiteralPath $DefaultIconPath).Path
    }
    $iconExt = [IO.Path]::GetExtension($iconSourcePath)
    if ([string]::IsNullOrWhiteSpace($iconExt)) { $iconExt = '.svg' }
    $iconRelPath = "./assets/icon$iconExt"
    $iconZipPath = "assets/icon$iconExt"

    # Build SKILL.md content (single source of truth for the role).
    if ($mode -eq 'direct-runtime') {
        $chatIntro = Require-NonEmptyString -Object $roleObj -Name 'chat_intro' -Context $ctx
        $skillDesc = Get-OptionalNonEmptyString -Object $roleObj -Name 'skill_description' -DefaultValue $chatIntro
        $quietLabel = Require-NonEmptyString -Object $roleObj -Name 'quiet_label' -Context $ctx
        $includeReplyTo = Require-Boolean -Object $roleObj -Name 'include_reply_to' -Context $ctx
        $rawBullets = Get-OptionalArrayProperty -Object $roleObj -Name 'capability_bullets' -Context $ctx
        $bulletLines = @(if ($null -ne $rawBullets) {
            foreach ($b in $rawBullets) {
                if ($b -isnot [string] -or [string]::IsNullOrWhiteSpace($b)) {
                    throw "Property 'capability_bullets' in $ctx must contain only non-empty strings."
                }
                $trimmed = $b.Trim()
                if ($trimmed.StartsWith('・', [StringComparison]::Ordinal)) {
                    '  - ' + $trimmed.Substring(1).Trim()
                } elseif ($trimmed.StartsWith('-', [StringComparison]::Ordinal)) {
                    '  ' + $trimmed
                } else {
                    '  - ' + $trimmed
                }
            }
        })
        $suppressZeroNotice = Require-Boolean -Object $roleObj -Name 'chat_suppress_zero_notice' -Context $ctx

        $routineTriggerSection = if ($parsedTasks.Count -gt 0) {
            $routineIntro = Require-NonEmptyString -Object $roleObj -Name 'routine_intro' -Context $ctx
            @'
- **定期起動（`$trigger = 'routine'`）**: {{ROUTINE_INTRO}}
  - トリガー文脈からタスク識別子と予定起動日時（タイムゾーン付き ISO 8601）を得られる場合は `$eventId = "<タスク識別子>_<予定起動日時>"` とする。得られない新規起動でも最初の書込み前に1回だけ `$eventId = "routine-<タスク識別子>-<単一GUIDリテラル>"` をリテラルとして固定する。
  - `$inputText` には今回の予定起動情報と対象条件のみを入れる。
'@.TrimEnd("`r", "`n").Replace("`r`n", "`n").Replace('{{ROUTINE_INTRO}}', $routineIntro, [StringComparison]::Ordinal)
        } else {
            '- **定期起動**: この役割には定期起動タスクは設定しない（通常チャットのみ対象）。'
        }

        $startReplyToLine = if ($includeReplyTo) {
            'if ($trigger -eq ''chat'' -and (Test-Path Variable:replyToOperationId) -and -not [string]::IsNullOrWhiteSpace($replyToOperationId)) { $startArgs += @(''--reply-to'',$replyToOperationId) }'
        } else {
            '# この役割では --reply-to を使用しない。'
        }
        $stopTimestampLabel = if ($parsedTasks.Count -gt 0) { '受付日時または予定起動日時' } else { '受付日時' }
        $chatZeroNoticeTail = if ($suppressZeroNotice) { '通常チャットでも正常な取得0件や正常な見送りは通知しない。' } else { '' }

        $renderedSkill = $skillTemplate
        if ($bulletLines.Count -gt 0) {
            $renderedSkill = $renderedSkill.Replace('{{CAPABILITY_BULLETS}}', ($bulletLines -join "`n"), [StringComparison]::Ordinal)
        } else {
            $renderedSkill = $renderedSkill.Replace("`n{{CAPABILITY_BULLETS}}`n", "`n", [StringComparison]::Ordinal)
        }

        $skillContent = $renderedSkill.
            Replace('{{SKILL_NAME}}', $roleId, [StringComparison]::Ordinal).
            Replace('{{SKILL_DESCRIPTION}}', (Escape-YamlDoubleQuoted -Value $skillDesc), [StringComparison]::Ordinal).
            Replace('{{DISPLAY_NAME}}', $displayName, [StringComparison]::Ordinal).
            Replace('{{BOT_ID}}', (Escape-PowerShellSingleQuoted -Value $roleId), [StringComparison]::Ordinal).
            Replace('{{HOST_NAME}}', $hostName, [StringComparison]::Ordinal).
            Replace('{{RUNTIME_EXE}}', (Escape-PowerShellSingleQuoted -Value $runtimeExe), [StringComparison]::Ordinal).
            Replace('{{CATALOG_PATH}}', (Escape-PowerShellSingleQuoted -Value $catalogPath), [StringComparison]::Ordinal).
            Replace('{{EXECUTION_CONFIG_PATH}}', (Escape-PowerShellSingleQuoted -Value $execConfigPath), [StringComparison]::Ordinal).
            Replace('{{DATA_ROOT}}', (Escape-PowerShellSingleQuoted -Value $dataRoot), [StringComparison]::Ordinal).
            Replace('{{CHAT_INTRO}}', $chatIntro, [StringComparison]::Ordinal).
            Replace('{{ROUTINE_TRIGGER_SECTION}}', $routineTriggerSection, [StringComparison]::Ordinal).
            Replace('{{START_REPLY_TO_LINE}}', $startReplyToLine, [StringComparison]::Ordinal).
            Replace('{{QUIET_LABEL}}', $quietLabel, [StringComparison]::Ordinal).
            Replace('{{STOP_TIMESTAMP_LABEL}}', $stopTimestampLabel, [StringComparison]::Ordinal).
            Replace('{{CHAT_ZERO_NOTICE_TAIL}}', $chatZeroNoticeTail, [StringComparison]::Ordinal)
    } else {
        $rawSkillPath = Require-NonEmptyString -Object $roleObj -Name 'skill_path' -Context $ctx
        $resolvedSkillPath = Resolve-RelativeAssetPath -RawPath $rawSkillPath -SearchBases $searchBases -Label "$ctx.skill_path"
        $skillContent = [IO.File]::ReadAllText($resolvedSkillPath, $utf8NoBom).Replace("`r`n", "`n")
        if (-not $skillContent.EndsWith("`n", [StringComparison]::Ordinal)) {
            $skillContent += "`n"
        }
    }

    Assert-SkillFrontmatter -Content $skillContent -Context $roleId
    if ($skillContent -match '\{\{[^\}]+\}\}') {
        throw "Rendered SKILL.md for role '$roleId' still contains unresolved placeholders."
    }

    $manifestObj = [ordered]@{
        name = $pluginName
        version = $pluginVersion
        description = $pluginDesc
        author = [ordered]@{
            name = $pluginAuthor
        }
        skills = './skills/'
        interface = [ordered]@{
            developerName = $pluginDeveloper
            displayName = $pluginDisplayName
            shortDescription = $pluginShortDesc
            longDescription = $pluginLongDesc
            category = $pluginCategory
            capabilities = @('skills')
            composerIcon = $iconRelPath
            logo = $iconRelPath
            defaultPrompt = @($defaultPrompts)
        }
    }
    $manifestJson = ($manifestObj | ConvertTo-Json -Depth 10) + "`n"

    $procedureRef = if ($ProcedureDelivery -eq 'plugin') {
        "Plugin ``$pluginName``（``skills/$roleId/SKILL.md``）"
    } else {
        $sep = if ($effectiveProcRoot.Contains('/') -and -not $effectiveProcRoot.Contains('\')) { '/' } else { '\' }
        "``$($effectiveProcRoot.TrimEnd('\', '/'))$sep$roleId$($sep)SKILL.md``"
    }

    $routineCell = if ($parsedTasks.Count -gt 0) {
        (@($parsedTasks | ForEach-Object {
            "必須: $($_.TaskName)（標準: $($_.Schedule) / 対象: $($_.TargetCondition) / 照合ヒント: $($_.MatchHint)）"
        }) -join '<br>')
    } else {
        '不要（定期タスクなし・保留理由にしない）'
    }
    $mappingRows.Add("| ``$roleId``（$displayName） | 必須: $procedureRef | 必須: 恒久指示の「$displayName」振り分け | $routineCell |")
    $customRuleLines.Add("- [$displayName / ``$roleId``] $chatRouting 実行手順の単一正本は $procedureRef に従う。")

    if ($parsedTasks.Count -gt 0) {
        foreach ($task in $parsedTasks) {
            $scheduledBlocks.Add(@"
### $($task.TaskName)（役割: ``$roleId`` / 照合ヒント: $($task.MatchHint)）

- 標準スケジュール: $($task.Schedule)（既存タスクを更新する場合は現行設定を引き継ぐ）
- 対象条件: $($task.TargetCondition)

``````text
定期起動（役割: $roleId / タスク: $($task.TaskName)）。
対象条件: $($task.TargetCondition)。
実行手順の単一正本 $procedureRef に従い、定期トリガー（routine）として処理してください。
``````
"@.TrimEnd("`r", "`n").Replace("`r`n", "`n"))
        }
    } else {
        $scheduledBlocks.Add("- ``$roleId``（$displayName）: 定期起動は不要（Scheduled タスクは作成しない）。")
    }

    $renderedArtifacts.Add([PSCustomObject]@{
        RoleId = $roleId
        PluginName = $pluginName
        ManifestJson = $manifestJson
        SkillContent = $skillContent
        IconSourcePath = $iconSourcePath
        IconZipPath = $iconZipPath
    })
}

$procedureSourceDescription = if ($ProcedureDelivery -eq 'plugin') {
    '   - 方式: **`plugin`（1役割 = 1独立 Plugin ZIP）**。各役割の `.zip`（`.codex-plugin/plugin.json` + `assets/` + `skills/<role_id>/SKILL.md`）を役割ごとに独立して導入・更新してください。他役割の Plugin には触れません。'
} else {
    "   - 方式: **`pc-file`（接続 PC 上の役割別手順ファイル）**。Scheduled 起動からカスタム Plugin の Skill が参照できない製品仕様であることを実機確認した場合のフォールバックです。接続 PC 上の ``$effectiveProcRoot`` 配下に役割ごとの ``<role_id>/SKILL.md`` を配置し、各役割はそのファイルだけを参照してください。"
}

$applyOutput = $applyTemplate.
    Replace('{{APPLY_TITLE}}', $applyTitle, [StringComparison]::Ordinal).
    Replace('{{APPLY_NOTES}}', $applyNotes, [StringComparison]::Ordinal).
    Replace('{{PROCEDURE_SOURCE_DESCRIPTION}}', $procedureSourceDescription, [StringComparison]::Ordinal).
    Replace('{{ROLE_MAPPING_TABLE}}', ($mappingRows -join "`n"), [StringComparison]::Ordinal).
    Replace('{{CUSTOM_RULES_BLOCK}}', ($customRuleLines -join "`n"), [StringComparison]::Ordinal).
    Replace('{{SCHEDULED_TRIGGERS_BLOCK}}', ($scheduledBlocks -join "`n`n"), [StringComparison]::Ordinal)

if ($applyOutput -match '\{\{[^\}]+\}\}') {
    throw "Rendered apply output still contains unresolved placeholders."
}

# Write per-role independent plugin directories (never touch/delete other roles' directories).
if (-not [string]::IsNullOrWhiteSpace($PluginOutDir)) {
    [IO.Directory]::CreateDirectory($PluginOutDir) | Out-Null
    foreach ($art in $renderedArtifacts) {
        $roleDir = Join-Path $PluginOutDir $art.RoleId
        $metaDir = Join-Path $roleDir '.codex-plugin'
        $skillDir = Join-Path (Join-Path $roleDir 'skills') $art.RoleId
        $iconDest = Join-Path $roleDir ($art.IconZipPath.Replace('/', [IO.Path]::DirectorySeparatorChar))
        [IO.Directory]::CreateDirectory($metaDir) | Out-Null
        [IO.Directory]::CreateDirectory($skillDir) | Out-Null
        [IO.Directory]::CreateDirectory((Split-Path -Parent $iconDest)) | Out-Null
        [IO.File]::WriteAllText((Join-Path $metaDir 'plugin.json'), $art.ManifestJson, $utf8NoBom)
        [IO.File]::WriteAllText((Join-Path $skillDir 'SKILL.md'), $art.SkillContent, $utf8NoBom)
        [IO.File]::Copy($art.IconSourcePath, $iconDest, $true)
    }
}

# Write per-role independent ZIP archives with POSIX '/' entry names (never touch/delete other roles' ZIPs).
if (-not [string]::IsNullOrWhiteSpace($PluginZipDir)) {
    [IO.Directory]::CreateDirectory($PluginZipDir) | Out-Null
    foreach ($art in $renderedArtifacts) {
        $entries = [ordered]@{
            '.codex-plugin/plugin.json' = $utf8NoBom.GetBytes($art.ManifestJson)
            $art.IconZipPath = [IO.File]::ReadAllBytes($art.IconSourcePath)
            "skills/$($art.RoleId)/SKILL.md" = $utf8NoBom.GetBytes($art.SkillContent)
        }
        $zipPath = Join-Path $PluginZipDir "$($art.RoleId).zip"
        Write-ZipFromEntries -ZipPath $zipPath -Entries $entries
    }
}

if (-not [string]::IsNullOrWhiteSpace($OutFile)) {
    $parent = Split-Path -Parent $OutFile
    if (-not [string]::IsNullOrWhiteSpace($parent)) {
        [IO.Directory]::CreateDirectory($parent) | Out-Null
    }
    [IO.File]::WriteAllText($OutFile, $applyOutput, $utf8NoBom)
} else {
    [Console]::Out.Write($applyOutput)
}
