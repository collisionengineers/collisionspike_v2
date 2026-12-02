using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Pegasus.ArchitectureTests;

public sealed class CiLaneTreeContractTests : IDisposable
{
    private static readonly Regex Sha1Pattern = new("^[0-9a-f]{40}$", RegexOptions.Compiled);

    private readonly string _repositoryRoot = RepositoryRoot.Find();
    private readonly string _testRoot = Path.Combine(Path.GetTempPath(), $"pegasus-ci-lane-tree-{Guid.NewGuid():N}");

    [Fact]
    public void ProseOnlyChangesLeaveAllLaneTreesUnchanged()
    {
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, "README.md", "updated readme", "docs: readme");
        Commit(repository, "docs/engineering/principal-api.openapi.yaml", "openapi: 3.1.0\n# updated", "docs: openapi");
        Commit(repository, ".agents/skills/pegasus-release/SKILL.md", "# updated skill", "docs: skill");

        var after = GetPlan(
            repository,
            "README.md",
            "docs/engineering/principal-api.openapi.yaml",
            ".agents/skills/pegasus-release/SKILL.md");

        Assert.Equal(before.CodeTree, after.CodeTree);
        Assert.Equal(before.InfrastructureTree, after.InfrastructureTree);
        Assert.Equal(before.ClassifierTree, after.ClassifierTree);
        Assert.False(after.Code);
        Assert.False(after.Infrastructure);
        Assert.False(after.Classifier);
    }

    [Theory]
    [InlineData("src/Pegasus.Core/Sample.cs", "class Sample { int X => 1; }")]
    [InlineData("docs/design/brand/logos/logo_no_margin.png", "updated-logo-bytes")]
    [InlineData("docs/principal-profiles/sop-guides/report_sending_sop.v5.yaml", "version: 5\nupdated: true")]
    public void CodeAndTestInputChangesInvalidateOnlyCodeTree(string path, string updatedContent)
    {
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, path, updatedContent, $"update {path}");
        var after = GetPlan(repository, path);

        Assert.NotEqual(before.CodeTree, after.CodeTree);
        Assert.Equal(before.InfrastructureTree, after.InfrastructureTree);
        Assert.Equal(before.ClassifierTree, after.ClassifierTree);
        Assert.True(after.Code);
        Assert.False(after.Infrastructure);
        Assert.False(after.Classifier);
    }

    [Fact]
    public void ClassifierChangesInvalidateOnlyClassifierTree()
    {
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, "src/pegasus-classifier-agent/src/index.ts", "export const v = 2;", "classifier update");
        var after = GetPlan(repository, "src/pegasus-classifier-agent/src/index.ts");

        Assert.Equal(before.CodeTree, after.CodeTree);
        Assert.Equal(before.InfrastructureTree, after.InfrastructureTree);
        Assert.NotEqual(before.ClassifierTree, after.ClassifierTree);
        Assert.False(after.Code);
        Assert.False(after.Infrastructure);
        Assert.True(after.Classifier);
    }

    [Fact]
    public void InfrastructureScriptChangesInvalidateOnlyInfrastructureTree()
    {
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, "scripts/Invoke-Release.ps1", "# updated release script", "release script update");
        var after = GetPlan(repository, "scripts/Invoke-Release.ps1");

        Assert.Equal(before.CodeTree, after.CodeTree);
        Assert.NotEqual(before.InfrastructureTree, after.InfrastructureTree);
        Assert.Equal(before.ClassifierTree, after.ClassifierTree);
        Assert.False(after.Code);
        Assert.True(after.Infrastructure);
        Assert.False(after.Classifier);
    }

    [Fact]
    public void InfrastructureBicepChangesInvalidateInfrastructureTree()
    {
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, "infra/main.bicep", "param location string = 'uksouth'", "bicep update");
        var after = GetPlan(repository, "infra/main.bicep");

        Assert.NotEqual(before.InfrastructureTree, after.InfrastructureTree);
        Assert.Equal(before.ClassifierTree, after.ClassifierTree);
        Assert.True(after.Infrastructure);
        Assert.False(after.Classifier);
    }

    [Theory]
    [InlineData(".github/workflows/ci.yml", "name: repository-check\n# updated")]
    [InlineData(".github/actions/lane-passed/action.yml", "name: lane-passed\n# updated")]
    [InlineData("scripts/Get-CiLanePlan.ps1", "# updated planner")]
    public void CiWorkflowAndPlannerChangesInvalidateAllLaneTrees(string path, string updatedContent)
    {
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, path, updatedContent, $"update {path}");
        var after = GetPlan(repository, path);

        Assert.NotEqual(before.CodeTree, after.CodeTree);
        Assert.NotEqual(before.InfrastructureTree, after.InfrastructureTree);
        Assert.NotEqual(before.ClassifierTree, after.ClassifierTree);
        Assert.True(after.Code);
        Assert.True(after.Infrastructure);
        Assert.True(after.Classifier);
    }

    [Fact]
    public void WebProgramChangeInvalidatesCodeAndInfrastructureTreesOnly()
    {
        // The release validation the infrastructure lane runs copies the real
        // Program.cs into its fixture and reads its required-key loop.
        var repository = CreateSeededRepository();
        var before = GetPlan(repository);

        Commit(repository, "src/Pegasus.Web/Program.cs", "// updated composition root", "program update");
        var after = GetPlan(repository, "src/Pegasus.Web/Program.cs");

        Assert.NotEqual(before.CodeTree, after.CodeTree);
        Assert.NotEqual(before.InfrastructureTree, after.InfrastructureTree);
        Assert.Equal(before.ClassifierTree, after.ClassifierTree);
        Assert.True(after.Code);
        Assert.True(after.Infrastructure);
        Assert.False(after.Classifier);
    }

    [Fact]
    public void DigestsAreValidFortyCharHexAndDistinctFromWholeTree()
    {
        var repository = CreateSeededRepository();
        var wholeTree = Git(repository, "rev-parse", "HEAD^{tree}").Output.Trim();
        var plan = GetPlan(repository);

        Assert.Matches(Sha1Pattern, plan.CodeTree);
        Assert.Matches(Sha1Pattern, plan.InfrastructureTree);
        Assert.Matches(Sha1Pattern, plan.ClassifierTree);
        Assert.NotEqual(wholeTree, plan.CodeTree);
        Assert.NotEqual(wholeTree, plan.InfrastructureTree);
        Assert.NotEqual(wholeTree, plan.ClassifierTree);
    }

    public void Dispose()
    {
        if (Directory.Exists(_testRoot))
        {
            AssertTemporaryDirectory(_testRoot);
            foreach (var file in Directory.EnumerateFiles(_testRoot, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }
            Directory.Delete(_testRoot, recursive: true);
        }
    }

    private string CreateSeededRepository()
    {
        Directory.CreateDirectory(_testRoot);
        var repository = Path.Combine(_testRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repository);
        Git(repository, "init", "--initial-branch=dev");
        AssertTemporaryRepositoryRoot(repository);
        Git(repository, "config", "user.name", "Pegasus Test");
        Git(repository, "config", "user.email", "pegasus-test@example.invalid");

        WriteFile(repository, "README.md", "initial readme");
        WriteFile(repository, "docs/engineering/principal-api.openapi.yaml", "openapi: 3.1.0");
        WriteFile(repository, "docs/design/brand/logos/logo_no_margin.png", "logo-bytes");
        WriteFile(repository, "docs/principal-profiles/sop-guides/report_sending_sop.v5.yaml", "version: 5");
        WriteFile(repository, ".agents/skills/pegasus-release/SKILL.md", "# skill");
        WriteFile(repository, ".github/workflows/ci.yml", "name: repository-check");
        WriteFile(repository, ".github/actions/lane-passed/action.yml", "name: lane-passed");
        WriteFile(repository, "scripts/Get-CiLanePlan.ps1", "# planner");
        WriteFile(repository, "scripts/Invoke-Release.ps1", "# release");
        WriteFile(repository, "infra/main.bicep", "param location string = 'ukwest'");
        WriteFile(repository, "src/Pegasus.Core/Sample.cs", "class Sample {}");
        WriteFile(repository, "src/pegasus-classifier-agent/src/index.ts", "export const v = 1;");

        Git(repository, "add", ".");
        Git(repository, "commit", "-m", "seed repository");
        return repository;
    }

    private LanePlan GetPlan(string repository, params string[] changedFiles)
    {
        var scriptPath = Path.Combine(_repositoryRoot, "scripts", "Get-CiLanePlan.ps1").Replace("'", "''");
        var repoPath = repository.Replace("'", "''");
        var filesArgument = changedFiles.Length == 0
            ? string.Empty
            : $" -ChangedFiles @({string.Join(", ", changedFiles.Select(f => $"'{f.Replace("'", "''")}'"))})";
        var command = $"& '{scriptPath}' -RepositoryPath '{repoPath}'{filesArgument} -AsJson";
        var result = Run("pwsh", _repositoryRoot, "-NoLogo", "-NoProfile", "-Command", command);

        Assert.Equal(0, result.ExitCode);

        using var document = JsonDocument.Parse(result.Output);
        var root = document.RootElement;
        return new LanePlan(
            root.GetProperty("code").GetBoolean(),
            root.GetProperty("infrastructure").GetBoolean(),
            root.GetProperty("classifier").GetBoolean(),
            root.GetProperty("migrations").GetString() ?? string.Empty,
            root.GetProperty("code_tree").GetString() ?? string.Empty,
            root.GetProperty("infrastructure_tree").GetString() ?? string.Empty,
            root.GetProperty("classifier_tree").GetString() ?? string.Empty);
    }

    private static void WriteFile(string repository, string relativePath, string content)
    {
        AssertTemporaryRepositoryRoot(repository);
        var fullPath = Path.Combine(repository, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllText(fullPath, content);
    }

    private static void Commit(string repository, string relativePath, string content, string message)
    {
        WriteFile(repository, relativePath, content);
        Git(repository, "add", relativePath);
        Git(repository, "commit", "-m", message);
    }

    private static CommandResult Git(string repository, params string[] arguments) =>
        Run("git", repository, arguments);

    private static CommandResult Run(string executable, string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        foreach (var name in startInfo.Environment.Keys
                     .Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase))
                     .ToArray())
        {
            startInfo.Environment.Remove(name);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        process.WaitForExit();
        var output = standardOutput.GetAwaiter().GetResult() + standardError.GetAwaiter().GetResult();
        var result = new CommandResult(process.ExitCode, output);
        if (executable == "git" && result.ExitCode != 0)
        {
            throw new InvalidOperationException($"git {string.Join(' ', arguments)} failed: {output}");
        }

        return result;
    }

    private static void AssertTemporaryRepositoryRoot(string repository)
    {
        var expected = Path.GetFullPath(repository).TrimEnd(Path.DirectorySeparatorChar);
        var temporaryParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Assert.StartsWith(temporaryParent, expected + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
        var actual = Git(repository, "rev-parse", "--show-toplevel").Output.Trim();
        Assert.True(string.Equals(
            expected,
            Path.GetFullPath(actual).TrimEnd(Path.DirectorySeparatorChar),
            OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal));
    }

    private static void AssertTemporaryDirectory(string directory)
    {
        var expected = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        var temporaryParent = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        Assert.StartsWith(temporaryParent, expected + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private sealed record CommandResult(int ExitCode, string Output);

    private sealed record LanePlan(
        bool Code,
        bool Infrastructure,
        bool Classifier,
        string Migrations,
        string CodeTree,
        string InfrastructureTree,
        string ClassifierTree);
}
