<#
.SYNOPSIS
    A scripted, fake Claude Code session for Shepherd Term demos and screen recordings.

.DESCRIPTION
    Prints Claude Code-style output (tool headers, results, numbered diffs, test runs, file paths,
    durations, token counts, a warning and an error) at typing speed, and drives Shepherd Term's agent
    status through the real CLI: `sterm state working|idle|needs-input` (uses STERM_PANE_ID, set in
    every Shepherd Term shell) and `sterm notify` when it needs a permission answer. It then waits for one
    line of input (type it, or `sterm send --pane <id> --text yes --enter`) and carries on.

    Nothing real happens: no files are read or changed, no commands are run.

    Runs on Windows PowerShell 5.1 and PowerShell 7. Outside Shepherd Term (no STERM_PANE_ID, or no
    sterm.exe) it still prints everything; it just doesn't report a state.

.PARAMETER Role
    api      - a Redis cache layer for the products API (asks at ~20 s)
    frontend - a React component plus tests; one failing test, then fixed (asks at ~33 s)
    docs     - README edits; rings the terminal bell when done (asks at ~46 s)

.PARAMETER Speed
    Pacing multiplier: 2 = twice as fast, 0.5 = half speed. Default 1 (about 70 s per role,
    plus the time a question waits for its answer).

.PARAMETER AutoContinueSeconds
    Answer our own question after this many seconds when nobody types (0 = wait for input).

.PARAMETER NoNotify
    Don't call `sterm notify` (no notification toast, nothing forwarded to Teams); the pane still
    turns "needs you" through `sterm state needs-input`.

.PARAMETER ExitWhenDone
    Exit after the final summary. By default the session stays open at an idle "> " prompt, like
    a real agent waiting for its next task (a shell prompt would mark the agent as exited).

.PARAMETER StermPath
    sterm.exe to use. Default: sterm.exe on PATH, else %LOCALAPPDATA%\Programs\ShepherdTerm\sterm.exe.

.EXAMPLE
    & .\demo\agents\fake-agent.ps1 -Role api -Speed 1.5
#>
[CmdletBinding()]
param(
    [ValidateSet('api', 'frontend', 'docs')]
    [string]$Role = 'api',
    [double]$Speed = 1.0,
    [double]$AutoContinueSeconds = 0,
    [switch]$NoNotify,
    [switch]$ExitWhenDone,
    [string]$StermPath
)

$ErrorActionPreference = 'Stop'
if ($Speed -le 0) { $Speed = 1.0 }

$ESC = [char]27
$BEL = [char]7
$Reset = "$ESC[0m"
$Dim = "$ESC[90m"
$Accent = "$ESC[38;5;209m"   # Claude's orange for the spinner and the permission box
$Bold = "$ESC[1m"

# ── Shepherd Term CLI ─────────────────────────────────────────────────────────

function Find-ShepherdTerm {
    if ($StermPath) { if (Test-Path -LiteralPath $StermPath) { return $StermPath } else { return $null } }
    $cmd = Get-Command sterm.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd) { return $cmd.Source }
    $installed = Join-Path $env:LOCALAPPDATA 'Programs\ShepherdTerm\sterm.exe'
    if (Test-Path -LiteralPath $installed) { return $installed }
    return $null
}

$script:ShepherdTerm = if ($env:STERM_PANE_ID) { Find-ShepherdTerm } else { $null }

# Starts sterm.exe without waiting (it takes up to ~1 s to start) and without letting its JSON reply
# reach the terminal. Calls are seconds apart, so they arrive in order.
function Invoke-ShepherdTerm {
    param([string[]]$Arguments)
    if (-not $script:ShepherdTerm) { return }
    try {
        $psi = New-Object System.Diagnostics.ProcessStartInfo
        $psi.FileName = $script:ShepherdTerm
        $psi.Arguments = ($Arguments | ForEach-Object { '"' + ($_ -replace '"', '\"') + '"' }) -join ' '
        $psi.UseShellExecute = $false
        $psi.CreateNoWindow = $true
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        [void][System.Diagnostics.Process]::Start($psi)
    } catch {
        # A demo must never stop because Shepherd Term isn't reachable.
    }
}

function Set-AgentState([string]$State) { Invoke-ShepherdTerm @('state', $State) }

# ── Output helpers ───────────────────────────────────────────────────

# $Pace stretches the whole script to ~80 s at -Speed 1.
$Pace = 1.6
function Pause-For([double]$Ms) { Start-Sleep -Milliseconds ([int][Math]::Max(1, $Ms * $Pace / $Speed)) }

# Types text in small bursts, like a streamed model response.
function Write-Burst([string]$Text, [int]$CharsPerTick = 6, [double]$TickMs = 18) {
    $i = 0
    while ($i -lt $Text.Length) {
        $n = [Math]::Min($Text.Length - $i, $CharsPerTick + (Get-Random -Minimum 0 -Maximum 5))
        # Never split an escape sequence across writes.
        $chunk = $Text.Substring($i, $n)
        $escAt = $chunk.LastIndexOf($ESC)
        if ($escAt -ge 0 -and $chunk.IndexOf('m', $escAt) -lt 0) {
            $end = $Text.IndexOf('m', $i + $escAt)
            if ($end -gt 0) { $n = $end - $i + 1; $chunk = $Text.Substring($i, $n) }
        }
        [Console]::Out.Write($chunk)
        $i += $n
        Pause-For $TickMs
    }
}

function Say([string]$Text = '', [double]$After = 120) {
    Write-Burst $Text
    [Console]::Out.Write("`r`n")
    Pause-For $After
}

# Whole line at once (tool output appears in one go).
function Line([string]$Text = '', [double]$After = 70) {
    [Console]::Out.Write($Text + "`r`n")
    Pause-For $After
}

function Tool([string]$Name, [string]$ToolArgs, [double]$After = 450) {
    Line ''
    Say "⏺ $Name($ToolArgs)" $After
}

function Result([string]$Text, [double]$After = 300) { Line "  ⎿  $Text" $After }
function More([string]$Text, [double]$After = 60) { Line "     $Text" $After }

function Assistant([string]$Text, [double]$After = 250) {
    Line ''
    Say "⏺ $Text" $After
}

$script:Tokens = 0
$script:Started = Get-Date

# "✻ Thinking… (3s · ↓ 1,204 tokens)" spinner, redrawn in place, then cleared.
function Think([string]$Verb = 'Thinking', [double]$Seconds = 2, [int]$AddTokens = 600) {
    $frames = @('·', '✢', '✳', '✶', '✻', '✽')
    $steps = [Math]::Max(1, [int]($Seconds * 1000 / 160))
    $from = $script:Tokens
    for ($k = 0; $k -lt $steps; $k++) {
        $script:Tokens = $from + [int]($AddTokens * ($k + 1) / $steps)
        $elapsed = [int]((Get-Date) - $script:Started).TotalSeconds
        $f = $frames[$k % $frames.Count]
        [Console]::Out.Write("`r$ESC[2K$Accent$f$Reset $Verb… ${Dim}(${elapsed}s · ↓ $('{0:N0}' -f $script:Tokens) tokens · esc to interrupt)$Reset")
        Pause-For 160
    }
    [Console]::Out.Write("`r$ESC[2K")
}

# A numbered diff like Claude Code's Edit result (`+`/`-` after the line number).
function Show-Diff([string[]]$Lines) {
    foreach ($l in $Lines) { Line "      $l" 45 }
    Pause-For 300
}

# Permission question: raise attention through Shepherd Term, wait for one line, report working again.
function Ask([string]$Title, [string]$Command, [string]$Question) {
    Line ''
    Line "$Accent╭──────────────────────────────────────────────────╮$Reset"
    Line "$Accent│$Reset $Bold$Title$Reset"
    Line "$Accent│$Reset   $Command"
    Line "$Accent│$Reset"
    Line "$Accent│$Reset Do you want to proceed?"
    Line "$Accent│$Reset ❯ 1. Yes"
    Line "$Accent│$Reset   2. No, and tell Claude what to do differently"
    Line "$Accent╰──────────────────────────────────────────────────╯$Reset"

    Set-AgentState 'needs-input'
    Write-Verbose ("needs-input at {0:N1}s" -f ((Get-Date) - $script:Started).TotalSeconds)
    if (-not $NoNotify) {
        Invoke-ShepherdTerm @('notify', '--title', "Claude Code ($Role)", '--body', "Permission needed: $Question")
    }

    [Console]::Out.Write('> ')
    $answer = Read-Answer
    if ([string]::IsNullOrWhiteSpace($answer)) { $answer = '1' }
    Set-AgentState 'working'
    Pause-For 300
    return $answer
}

function Read-Answer {
    if ($AutoContinueSeconds -le 0 -or [Console]::IsInputRedirected) {
        return [Console]::In.ReadLine()
    }
    # Wait for typing; answer ourselves when nothing arrives in time.
    $deadline = (Get-Date).AddSeconds($AutoContinueSeconds)
    $typed = New-Object System.Text.StringBuilder
    while ($true) {
        if ([Console]::KeyAvailable) {
            $key = [Console]::ReadKey($true)
            if ($key.Key -eq 'Enter') { [Console]::Out.Write("`r`n"); return $typed.ToString() }
            if ($key.Key -eq 'Backspace') {
                if ($typed.Length -gt 0) { [void]$typed.Remove($typed.Length - 1, 1); [Console]::Out.Write("`b `b") }
                continue
            }
            if ($key.KeyChar -ge ' ') { [void]$typed.Append($key.KeyChar); [Console]::Out.Write($key.KeyChar) }
            $deadline = (Get-Date).AddSeconds($AutoContinueSeconds)
        } elseif ((Get-Date) -gt $deadline -and $typed.Length -eq 0) {
            [Console]::Out.Write("1`r`n")
            return '1'
        } else {
            Start-Sleep -Milliseconds 50
        }
    }
}

function Banner([string]$Task) {
    Line "$Accent✻$Reset ${Bold}Welcome to Claude Code$Reset ${Dim}(demo · $Role)$Reset" 80
    # A made-up project path (never the real working directory).
    $cwd = @{ api = '~/shop-api'; frontend = '~/web-client'; docs = '~/docs' }[$Role]
    Line "${Dim}  cwd: $cwd$Reset" 400
    Line ''
    Say "${Dim}>$Reset $Task" 600
}

function Finish([string[]]$Summary, [string]$Footer) {
    Assistant $Summary[0] 120
    foreach ($s in $Summary[1..($Summary.Count - 1)]) { Say "  $s" 90 }
    Line ''
    $elapsed = [int]((Get-Date) - $script:Started).TotalSeconds
    Line "$Accent✻$Reset Worked for $([int]($elapsed / 60))m $($elapsed % 60)s · ↓ $('{0:N0}' -f $script:Tokens) tokens · $Footer" 200
    Set-AgentState 'idle'
}

# ── Storylines ───────────────────────────────────────────────────────

function Run-Api {
    Banner 'Add a Redis cache in front of the products API'
    Think 'Thinking' 1.4 900
    Assistant "I'll add a read-through Redis cache to the products repository."
    Tool 'Read' 'src/api/products.ts'
    Result 'Read 214 lines'
    Tool 'Read' 'src/api/cache.ts'
    Result 'Read 120 lines'
    Tool 'Grep' 'pattern: "getProduct", path: "src/"'
    Result 'Found 6 matches in 3 files'
    More 'src/api/products.ts:42'
    More 'src/api/routes/products.ts:17'
    More 'src/web/hooks/useProduct.ts:9' 400
    Think 'Planning' 2.0 700
    Tool 'Bash' 'npm ls redis'
    Result '└── (empty)'
    More 'npm warn config production Use `--omit=dev` instead.' 500
    Assistant "The redis client isn't installed yet."

    [void](Ask 'Bash command' 'npm install redis' 'run npm install redis?')

    Tool 'Bash' 'npm install redis'
    Pause-For 1400
    Result 'added 9 packages, and audited 412 packages in 2.4s'
    More 'found 0 vulnerabilities' 400
    Think 'Writing' 2.4 1500
    Tool 'Edit' 'src/api/cache.ts'
    Result 'Updated src/api/cache.ts with 9 additions and 1 removal'
    Show-Diff @(
        '38   import { createClient } from "redis";',
        '39 + const redis = createClient({ url: process.env.REDIS_URL });',
        '40 + const TTL_SECONDS = 300;',
        '41',
        '42   export async function getProduct(id: string) {',
        '43 -   return repo.find(id);',
        '43 +   const key = `product:${id}`;',
        '44 +   const hit = await redis.get(key);',
        '45 +   if (hit) return JSON.parse(hit) as Product;',
        '46 +   const product = await repo.find(id);',
        '47 +   await redis.set(key, JSON.stringify(product), { EX: TTL_SECONDS });',
        '48 +   return product;',
        '49   }'
    )
    Tool 'Bash' 'npx tsc --noEmit'
    Pause-For 900
    Result 'src/api/routes/products.ts:17:23 - error TS2345: Argument of type'
    More "'number' is not assignable to parameter of type 'string'." 500
    Think 'Fixing' 1.6 600
    Tool 'Edit' 'src/api/routes/products.ts'
    Result 'Updated src/api/routes/products.ts with 1 addition and 1 removal'
    Show-Diff @(
        '17 -   const product = await getProduct(req.params.id);',
        '17 +   const product = await getProduct(String(req.params.id));'
    )
    Tool 'Bash' 'npm test'
    Pause-For 1600
    Result 'PASS src/api/cache.test.ts (1.2s)'
    More 'PASS src/api/products.test.ts (0.8s)'
    More 'PASS src/api/routes/products.test.ts (0.6s)'
    More ''
    More 'Tests: 42 passed, 42 total'
    More 'Time:  3.1s' 600
    Finish @(
        'Done. Products are now cached in Redis for 5 minutes.',
        '• src/api/cache.ts:43 - read-through get/set with a 300s TTL',
        '• src/api/routes/products.ts:17 - fixed the id type',
        '• 42 tests pass; set REDIS_URL in .env before deploying'
    ) '3 files changed'
}

function Run-Frontend {
    Banner 'Build a ProductCard component with tests'
    Think 'Thinking' 2.6 800
    Assistant "I'll look at the existing components first."
    Tool 'Glob' 'src/web/components/**/*.tsx'
    Result 'Found 14 files'
    Tool 'Read' 'src/web/components/PriceTag.tsx'
    Result 'Read 48 lines'
    Tool 'Read' 'src/web/hooks/useProduct.ts'
    Result 'Read 31 lines' 500
    Think 'Designing' 2.2 900
    Tool 'Write' 'src/web/components/ProductCard.tsx'
    Result 'Wrote 52 lines to src/web/components/ProductCard.tsx'
    Show-Diff @(
        ' 1 + import { PriceTag } from "./PriceTag";',
        ' 2 + import { useProduct } from "../hooks/useProduct";',
        ' 3 +',
        ' 4 + export function ProductCard({ id }: { id: string }) {',
        ' 5 +   const { product, loading } = useProduct(id);',
        ' 6 +   if (loading) return <Skeleton lines={3} />;',
        ' 7 +   return ('
    )
    Tool 'Write' 'src/web/components/ProductCard.test.tsx'
    Result 'Wrote 38 lines to src/web/components/ProductCard.test.tsx' 500
    Tool 'Bash' 'npx vitest run ProductCard'
    Pause-For 1500
    Result 'FAIL src/web/components/ProductCard.test.tsx (0.9s)'
    More '  × shows the sale price (12ms)'
    More '    Error: Unable to find an element with the text: $19.99'
    More '    at src/web/components/ProductCard.test.tsx:27:12'
    More ''
    More 'Tests: 1 failed, 4 passed, 5 total' 500
    Think 'Debugging' 2.0 700
    Assistant 'The test expects the sale price, but the card shows the list price.'

    [void](Ask 'Bash command' 'npx vitest --watch ProductCard' 'run the ProductCard tests in watch mode?')

    Tool 'Edit' 'src/web/components/ProductCard.tsx'
    Result 'Updated src/web/components/ProductCard.tsx with 1 addition and 1 removal'
    Show-Diff @(
        '14 -       <PriceTag amount={product.listPrice} />',
        '14 +       <PriceTag amount={product.salePrice ?? product.listPrice} />'
    )
    Tool 'Bash' 'npx vitest run ProductCard'
    Pause-For 1300
    Result 'PASS src/web/components/ProductCard.test.tsx (0.8s)'
    More ''
    More 'Tests: 5 passed, 5 total'
    More 'Time:  1.4s' 500
    Think 'Polishing' 1.8 500
    Tool 'Bash' 'npm run lint -- src/web/components'
    Result 'warning: React Hook useMemo has a missing dependency: "id"'
    More 'src/web/components/ProductCard.tsx:9:5  (react-hooks/exhaustive-deps)' 500
    Tool 'Edit' 'src/web/components/ProductCard.tsx'
    Result 'Updated src/web/components/ProductCard.tsx with 1 addition and 1 removal'
    Show-Diff @(
        ' 9 -   const label = useMemo(() => formatName(product), [product]);',
        ' 9 +   const label = useMemo(() => formatName(product), [product, id]);'
    )
    Finish @(
        'ProductCard is ready.',
        '• src/web/components/ProductCard.tsx:14 - shows the sale price',
        '• 5 tests pass, lint is clean'
    ) '2 files created'
}

function Run-Docs {
    Banner 'Update the README for the new cache and ProductCard'
    Think 'Thinking' 2.4 600
    Tool 'Read' 'README.md'
    Result 'Read 312 lines'
    Tool 'Read' 'docs/configuration.md'
    Result 'Read 88 lines'
    Tool 'Grep' 'pattern: "REDIS_URL", path: "."'
    Result 'Found 2 matches in 2 files' 500
    Think 'Outlining' 2.6 900
    Assistant 'Two sections need changes: Configuration and Components.'
    Tool 'Edit' 'docs/configuration.md'
    Result 'Updated docs/configuration.md with 6 additions'
    Show-Diff @(
        '41 + ### Caching',
        '42 + Product reads go through Redis (`src/api/cache.ts`).',
        '43 + Set `REDIS_URL`, e.g. `redis://localhost:6379`.',
        '44 + Entries expire after 300s.'
    )
    Think 'Checking links' 2.4 500
    Tool 'Bash' 'npx markdown-link-check README.md'
    Pause-For 1600
    Result 'FILE: README.md'
    More '[✓] docs/configuration.md'
    More '[✓] docs/components.md'
    More '[✖] docs/deploy.md → Status: 404'
    More 'warning: 1 dead link found' 500
    Think 'Fixing' 1.8 400
    Tool 'Edit' 'README.md'
    Result 'Updated README.md with 1 addition and 1 removal'
    Show-Diff @(
        '57 - See [deploying](docs/deploy.md).',
        '57 + See [deploying](docs/deployment.md).'
    )
    Think 'Reviewing' 2.6 700
    Assistant 'The README intro still describes the old architecture.'

    [void](Ask 'Edit file' 'README.md (rewrite the Architecture section)' 'rewrite the README Architecture section?')

    Tool 'Edit' 'README.md'
    Result 'Updated README.md with 7 additions and 4 removals'
    Show-Diff @(
        '12 - The API reads products straight from Postgres.',
        '12 + The API reads products through a Redis cache',
        '13 + (src/api/cache.ts), falling back to Postgres.',
        '14 + The web app renders them with <ProductCard>.'
    )
    Tool 'Bash' 'npx markdown-link-check README.md'
    Pause-For 1200
    Result 'All 23 links are OK (1.1s)' 500
    Finish @(
        'Docs updated.',
        '• README.md:12 - new Architecture section',
        '• docs/configuration.md:41 - Caching and REDIS_URL'
    ) '2 files changed'
    # Like Claude Code's terminal-bell notification when it's done and waiting.
    [Console]::Out.Write($BEL)
}

# ── Main ─────────────────────────────────────────────────────────────

$previousOut = [Console]::OutputEncoding
try {
    # Windows PowerShell 5.1 writes the console's OEM code page by default; ⏺ ⎿ ↓ need UTF-8.
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
} catch { }

try {
    Set-AgentState 'working'
    switch ($Role) {
        'api' { Pause-For 300; Run-Api }
        'frontend' { Pause-For 900; Run-Frontend }
        'docs' { Pause-For 3500; Run-Docs }
    }

    if (-not $ExitWhenDone) {
        # Stay "running" at an idle input box; a shell prompt would mark the agent as exited.
        while ($true) {
            Line ''
            [Console]::Out.Write("$Dim>$Reset ")
            $text = [Console]::In.ReadLine()
            if ($null -eq $text) { break }
            if ($text.Trim() -in @('/exit', 'exit', 'quit')) { break }
            Set-AgentState 'working'
            Think 'Thinking' 1.5 300
            Assistant "(demo) This is a scripted session; type /exit to leave."
            Set-AgentState 'idle'
        }
    }
} finally {
    Set-AgentState 'clear'
    try { [Console]::OutputEncoding = $previousOut } catch { }
}
