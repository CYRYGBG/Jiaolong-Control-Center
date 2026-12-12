$ErrorActionPreference = 'Stop'
if ((git rev-parse --is-inside-work-tree) -ne 'true') { throw '需要在独立 Git 仓库内运行' }
$allowed = '^(docs/preview\.png|README\.md|BUILD\.md|LICENSE(\.md)?|NOTICE(\.md)?|\.gitignore|\.gitattributes|\.githooks/pre-commit|changes\.json|build\.py|installer/(Setup\.cs|app\.manifest|package\.py)|tests/test_install\.py|src/[\w.-]+\.cs|src/Project\.template|tests/[\w-]+\.ps1|tools/baml2xaml/(Program\.cs|baml2xaml\.csproj)|traffic-monitor-plugin/(Cargo\.(toml|lock)|src/[\w-]+\.rs))$'
$names = git -c core.quotePath=false diff --cached --name-only --no-renames --diff-filter=ACMT
if ($LASTEXITCODE) { throw '读取暂存文件失败' }
foreach ($name in $names) {
    if ($name -cnotmatch $allowed) { throw "未审核的路径 $name" }
    $mode = git ls-files --stage -- $name
    if ($LASTEXITCODE -or $mode -notmatch '^100(644|755) ') { throw "不是普通文件 $name" }
    if ($name -eq 'docs/preview.png') { Write-Warning "请人工复核界面截图"; continue }
    $text = git show ":$name"
    if ($LASTEXITCODE -or ($text -match '((?<![A-Z0-9])[A-Z]:[\\/]|[/\\]Users[/\\]|[/\\]home[/\\]|sess_[0-9a-f-]{16,}|\.(zcode|codex)[\\/]|S-1-5-21-[0-9-]+)')) {
        throw "读取失败或发现本机信息 $name"
    }
}
$scanner = git config --local --get jiaolong.gitleaksPath
if (!$scanner) { $scanner = 'gitleaks' }
& $scanner git --pre-commit --staged --redact=100 --no-banner
if ($LASTEXITCODE) { throw '密钥检查未通过' }
