using ClaudeOrch.Core;
using Xunit;

namespace ClaudeOrch.Tests;

public sealed class BashGuardTests
{
    [Theory]
    [InlineData("git status")]
    [InlineData("git diff HEAD~1")]
    [InlineData("git log -n 5 --oneline")]
    [InlineData("git -C /tmp/repo status")]
    [InlineData("git branch")]
    [InlineData("ls -la src/")]
    [InlineData("dir src")]
    [InlineData("rg \"foo\" src/")]
    [InlineData("grep -rn \"bar\" src/ 2>&1")]
    [InlineData("cat README.md | head -n 20")]
    [InlineData("pytest -q >/dev/null 2>&1")]
    [InlineData("dotnet test --no-restore")]
    [InlineData("dotnet build -c Release")]
    [InlineData("npm test")]
    [InlineData("npm run lint")]
    [InlineData("tsc --noEmit")]
    [InlineData("go test ./...")]
    [InlineData("cargo check")]
    [InlineData("ruff check .")]
    [InlineData("echo hi > /dev/null")]
    [InlineData("dotnet test >$null")]
    [InlineData("claude-orch ctl status --json")]
    [InlineData("claude-orch ctl doctor")]
    [InlineData("node -e \"console.log(1 > 0)\"")]
    [InlineData("curl -s https://example.com/health")]
    [InlineData("wget --spider https://example.com")]
    public void CheckReadOnlyBash_AllowsSafeCommands(string command)
    {
        var (allowed, reason) = BashGuard.CheckReadOnlyBash(command);
        Assert.True(allowed, $"Expected allowed for '{command}', got denied: {reason}");
    }

    [Theory]
    [InlineData("rm -rf build/")]
    [InlineData("mv a.txt b.txt")]
    [InlineData("cp a.txt b.txt")]
    [InlineData("touch new.txt")]
    [InlineData("mkdir tmpdir")]
    [InlineData("echo hello > out.txt")]
    [InlineData("echo hello >> out.txt")]
    [InlineData("cat a.txt | tee out.txt")]
    [InlineData("sed -i 's/a/b/' file.cs")]
    [InlineData("sed --in-place 's/a/b/' file.cs")]
    [InlineData("perl -pi -e 's/a/b/' file.cs")]
    [InlineData("git add .")]
    [InlineData("git commit -m 'msg'")]
    [InlineData("git checkout -b feat")]
    [InlineData("git reset --hard")]
    [InlineData("git push origin main")]
    [InlineData("git branch -D old-branch")]
    [InlineData("git tag -a v1.0 -m release")]
    [InlineData("curl -o out.json https://example.com")]
    [InlineData("curl -X POST https://example.com/api")]
    [InlineData("curl -d '{\"a\":1}' https://example.com/api")]
    [InlineData("wget https://example.com/file.tar.gz")]
    [InlineData("npm install lodash")]
    [InlineData("pip install requests")]
    [InlineData("python3 -m pip install flask")]
    [InlineData("dotnet add package Newtonsoft.Json")]
    [InlineData("cargo add serde")]
    [InlineData("python3 -c \"open('x.txt', 'w').write('boom')\"")]
    [InlineData("python3 -c \"import pathlib; pathlib.Path('x').write_text('boom')\"")]
    [InlineData("node -e \"require('fs').writeFileSync('x', 'y')\"")]
    [InlineData("claude-orch ctl off")]
    [InlineData("git status && rm -f stray.tmp")]
    // Windows / PowerShell mutators
    [InlineData("del temp.txt")]
    [InlineData("Remove-Item -Recurse -Force bin")]
    [InlineData("Set-Content -Path foo.txt -Value bar")]
    [InlineData("Add-Content foo.txt bar")]
    [InlineData("Out-File -FilePath foo.txt")]
    [InlineData("New-Item -ItemType File foo.txt")]
    [InlineData("Copy-Item a.cs b.cs")]
    [InlineData("Move-Item a.cs b.cs")]
    [InlineData("robocopy src dst")]
    [InlineData("& \"Set-Content\" -Path foo.txt -Value bar")]
    public void CheckReadOnlyBash_BlocksMutatingCommands(string command)
    {
        var (allowed, _) = BashGuard.CheckReadOnlyBash(command);
        Assert.False(allowed, $"Expected blocked for '{command}'");
    }

    [Theory]
    [InlineData("git diff", true)]
    [InlineData("git status", true)]
    [InlineData("git log -n 5", true)]
    [InlineData("cat src/Program.cs", true)]
    [InlineData("head -n 20 file.txt", true)]
    [InlineData("tail -n 20 file.txt", true)]
    [InlineData("dotnet test", false)]
    [InlineData("rm -rf foo", false)]
    [InlineData("echo x > out.txt", false)]
    [InlineData("git add .", false)]
    public void CheckCircuitBreakerBash_RestrictsStrictly(string command, bool expectedAllowed)
    {
        var (allowed, _) = BashGuard.CheckCircuitBreakerBash(command);
        Assert.Equal(expectedAllowed, allowed);
    }

    [Theory]
    [InlineData("dotnet test", "", true)]
    [InlineData("dotnet build -c Release", "", true)]
    [InlineData("dotnet format --verify-no-changes", "", true)]
    [InlineData("pytest -q", "", true)]
    [InlineData("python3 -m unittest discover", "", true)]
    [InlineData("npm test", "", true)]
    [InlineData("npm run typecheck", "", true)]
    [InlineData("npx tsc --noEmit", "", true)]
    [InlineData("go test ./...", "", true)]
    [InlineData("cargo clippy", "", true)]
    [InlineData("git status && pytest -q", "", true)]
    [InlineData("& \"C:\\Users\\Admin\\.dotnet\\dotnet.exe\" test", "", true)]
    [InlineData("scripts/verify.sh", "scripts/verify.sh", true)]
    [InlineData("grep -rn missing src/", "", false)]
    [InlineData("rg pattern src/", "", false)]
    [InlineData("diff a.txt b.txt", "", false)]
    [InlineData("which dotnet", "", false)]
    [InlineData("where dotnet", "", false)]
    [InlineData("command -v claude", "", false)]
    [InlineData("git status", "", false)]
    [InlineData("git diff", "", false)]
    [InlineData("ls -la", "", false)]
    [InlineData("echo hello", "", false)]
    public void IsVerificationCommand_ClassifiesCorrectly(string command, string registered, bool expected)
    {
        Assert.Equal(expected, BashGuard.IsVerificationCommand(command, registered));
    }
}
