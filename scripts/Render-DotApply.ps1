#requires -Version 7.4
<#
.SYNOPSIS
    Render a Business Dot configuration prompt from the canonical dot-apply-in-chat template and a parameters JSON file.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$ParametersPath,

    [string]$TemplatePath = (Join-Path $PSScriptRoot '..\templates\dot-apply-in-chat.md'),

    [string]$OutFile
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Require-Property {
    param(
        [Parameter(Mandatory)]$Object,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Context
    )
    if ($null -eq $Object.PSObject.Properties[$Name]) {
        throw "Missing required property '$Name' in $Context."
    }
    return $Object.$Name
}

function Require-NonEmptyString {
    param(
        [Parameter(Mandatory)]$Object,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Context
    )
    $value = Require-Property -Object $Object -Name $Name -Context $Context
    if ($value -isnot [string] -or [string]::IsNullOrWhiteSpace($value)) {
        throw "Property '$Name' in $Context must be a non-empty string."
    }
    return $value
}

function Require-Boolean {
    param(
        [Parameter(Mandatory)]$Object,
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Context
    )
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

if (!(Test-Path -LiteralPath $ParametersPath -PathType Leaf)) {
    throw "Parameters file not found: $ParametersPath"
}
if (!(Test-Path -LiteralPath $TemplatePath -PathType Leaf)) {
    throw "Template file not found: $TemplatePath"
}

$utf8NoBom = [Text.UTF8Encoding]::new($false)
$template = [IO.File]::ReadAllText($TemplatePath, $utf8NoBom).Replace("`r`n", "`n")
$params = ([IO.File]::ReadAllText($ParametersPath, $utf8NoBom) | ConvertFrom-Json -ErrorAction Stop)

$applyTitle = Require-NonEmptyString -Object $params -Name 'apply_title' -Context 'root'
$applyNotesNode = Require-Property -Object $params -Name 'apply_notes' -Context 'root'
if ($applyNotesNode -is [System.Array]) {
    $applyNotes = (@($applyNotesNode | ForEach-Object { [string]$_ }) -join "`n")
} elseif ($applyNotesNode -is [string] -and -not [string]::IsNullOrWhiteSpace($applyNotesNode)) {
    $applyNotes = $applyNotesNode
} else {
    throw "Property 'apply_notes' in root must be a non-empty string or array of strings."
}

$hostName = Require-NonEmptyString -Object $params -Name 'host_name' -Context 'root'
$exchangeRoot = Require-NonEmptyString -Object $params -Name 'exchange_root' -Context 'root'
$directRun = ''
if ($null -ne $params.PSObject.Properties['direct_runtime']) {
    $runtime = $params.direct_runtime
    $exe = Escape-PowerShellSingleQuoted (Require-NonEmptyString $runtime 'executable' 'direct_runtime')
    $catalog = Escape-PowerShellSingleQuoted (Require-NonEmptyString $runtime 'catalog' 'direct_runtime')
    $remote = Escape-PowerShellSingleQuoted (Require-NonEmptyString $runtime 'remote' 'direct_runtime')
    $dataRoot = Escape-PowerShellSingleQuoted (Require-NonEmptyString $runtime 'data_root' 'direct_runtime')
    $directRun = @"
常駐監視の代わりに、request.json を作成した直後と、この実行で result ファイルを保存した直後に、接続PCで次を実行する（再接続時は同じファイルを確認して必要な回収だけを行う）。別受付を走査しない。起動失敗または busy は本人への障害報告対象とし、別IDを作らない。処理の結果は引き続き同じ response.json を読む。
& '$exe' dot-exchange --mode once --request-key `$reqKey --data-root '$dataRoot' --exchange-dir `$exchangeRoot --catalog '$catalog' --remote '$remote' --bots `$bot
"@
}
$botsNode = Require-Property -Object $params -Name 'bots' -Context 'root'
$bots = @($botsNode)
if ($bots.Count -eq 0) {
    throw "Property 'bots' in root must be a non-empty array."
}

$startMarker = "<!-- BOT_SECTION_START -->`n"
$endMarker = "<!-- BOT_SECTION_END -->"
$startIdx = $template.IndexOf($startMarker, [StringComparison]::Ordinal)
$endIdx = $template.IndexOf($endMarker, [StringComparison]::Ordinal)
if ($startIdx -lt 0 -or $endIdx -le $startIdx) {
    throw "Template is missing BOT_SECTION_START / BOT_SECTION_END markers: $TemplatePath"
}

$headerTemplate = $template.Substring(0, $startIdx)
$sectionTemplate = $template.Substring($startIdx + $startMarker.Length, $endIdx - ($startIdx + $startMarker.Length)).TrimEnd("`n")
$footerTemplate = $template.Substring($endIdx + $endMarker.Length).Trim("`n")

$renderedSections = [System.Collections.Generic.List[string]]::new()
for ($i = 0; $i -lt $bots.Count; $i++) {
    $botObj = $bots[$i]
    $ctx = "bots[$i]"
    $botId = Require-NonEmptyString -Object $botObj -Name 'bot_id' -Context $ctx
    $chatHeading = Require-NonEmptyString -Object $botObj -Name 'chat_heading' -Context $ctx
    $routineHeading = Require-NonEmptyString -Object $botObj -Name 'routine_heading' -Context $ctx
    $chatIntro = Require-NonEmptyString -Object $botObj -Name 'chat_intro' -Context $ctx
    $routineIntro = Require-NonEmptyString -Object $botObj -Name 'routine_intro' -Context $ctx
    $quietLabel = Require-NonEmptyString -Object $botObj -Name 'quiet_label' -Context $ctx
    $includeReplyTo = Require-Boolean -Object $botObj -Name 'include_reply_to' -Context $ctx
    $execNoteNode = Require-Property -Object $botObj -Name 'execute_header_note' -Context $ctx
    if ($execNoteNode -isnot [string]) {
        throw "Property 'execute_header_note' in $ctx must be a string."
    }
    $executeHeaderNote = [string]$execNoteNode
    $bulletsNode = Require-Property -Object $botObj -Name 'capability_bullets' -Context $ctx
    $bullets = @($bulletsNode | ForEach-Object { [string]$_ })
    if ($bullets.Count -eq 0) {
        throw "Property 'capability_bullets' in $ctx must be a non-empty array."
    }
    $capabilityBullets = ($bullets -join "`n")
    $suppressZeroNotice = Require-Boolean -Object $botObj -Name 'chat_suppress_zero_notice' -Context $ctx

    $chatRequestCreate = if ($includeReplyTo) {
        @"
if (!(Test-Path -LiteralPath `$reqPath -PathType Leaf)) {
    `$reqBody = @{ bot = `$bot; trigger = 'chat'; event = `$eventId; text = `$rawUserText; received_at_utc = [DateTimeOffset]::UtcNow.ToString('O') }
    if (`$replyToOperationId) { `$reqBody.reply_to = `$replyToOperationId }
    `$reqJson = `$reqBody | ConvertTo-Json -Compress
    `$reqTmp = `$reqPath + '.tmp'
    [IO.File]::WriteAllText(`$reqTmp, `$reqJson, `$utf8)
    [IO.File]::Move(`$reqTmp, `$reqPath, `$true)
}
"@.TrimEnd("`r", "`n").Replace("`r`n", "`n")
    } else {
        @"
if (!(Test-Path -LiteralPath `$reqPath -PathType Leaf)) {
    `$reqJson = @{ bot = `$bot; trigger = 'chat'; event = `$eventId; text = `$rawUserText; received_at_utc = [DateTimeOffset]::UtcNow.ToString('O') } | ConvertTo-Json -Compress
    `$reqTmp = `$reqPath + '.tmp'
    [IO.File]::WriteAllText(`$reqTmp, `$reqJson, `$utf8)
    [IO.File]::Move(`$reqTmp, `$reqPath, `$true)
}
"@.TrimEnd("`r", "`n").Replace("`r`n", "`n")
    }

    $chatZeroNoticeTail = if ($suppressZeroNotice) { '正常な取得0件や正常な見送りは通知しない。' } else { '' }

    $section = $sectionTemplate
    $replacements = [ordered]@{
        '{{HOST_NAME}}'             = $hostName
        '{{BOT_ID}}'                = (Escape-PowerShellSingleQuoted -Value $botId)
        '{{EXCHANGE_ROOT}}'         = (Escape-PowerShellSingleQuoted -Value $exchangeRoot)
        '{{CHAT_HEADING}}'          = $chatHeading
        '{{ROUTINE_HEADING}}'       = $routineHeading
        '{{CHAT_INTRO}}'            = $chatIntro
        '{{ROUTINE_INTRO}}'         = $routineIntro
        '{{CHAT_REQUEST_CREATE}}'   = $chatRequestCreate
        '{{DIRECT_RUNTIME}}'       = $directRun
        '{{QUIET_LABEL}}'           = $quietLabel
        '{{EXECUTE_HEADER_NOTE}}'   = $executeHeaderNote
        '{{CAPABILITY_BULLETS}}'    = $capabilityBullets
        '{{CHAT_ZERO_NOTICE_TAIL}}' = $chatZeroNoticeTail
    }
    foreach ($entry in $replacements.GetEnumerator()) {
        $section = $section.Replace($entry.Key, $entry.Value, [StringComparison]::Ordinal)
    }
    $renderedSections.Add($section)
}

$header = $headerTemplate.
    Replace('{{APPLY_TITLE}}', $applyTitle, [StringComparison]::Ordinal).
    Replace('{{APPLY_NOTES}}', $applyNotes, [StringComparison]::Ordinal).
    TrimEnd("`n")

$parts = [System.Collections.Generic.List[string]]::new()
$parts.Add($header)
foreach ($sec in $renderedSections) {
    $parts.Add($sec)
}
if (-not [string]::IsNullOrWhiteSpace($footerTemplate)) {
    $parts.Add($footerTemplate)
}
$output = ($parts -join "`n`n") + "`n"

if ($output -match '\{\{[^\}]+\}\}' -or $output.Contains('BOT_SECTION_')) {
    throw "Rendered output still contains unresolved placeholders."
}

if (-not [string]::IsNullOrWhiteSpace($OutFile)) {
    $parent = Split-Path -Parent $OutFile
    if (-not [string]::IsNullOrWhiteSpace($parent)) {
        [IO.Directory]::CreateDirectory($parent) | Out-Null
    }
    [IO.File]::WriteAllText($OutFile, $output, $utf8NoBom)
} else {
    [Console]::Out.Write($output)
}
