using System;
using System.IO;
using System.Threading.Tasks;
using Orbit.Services.Commands;
using Orbit.Services.Commands.Handlers;
using Orbit.Services.FileSystem;
using Xunit;

namespace Orbit.Tests;

public class FileSystemServiceTests : IDisposable
{
    private readonly string _testRoot;
    private readonly FileSystemService _service;

    public FileSystemServiceTests()
    {
        _testRoot = Path.Combine(Path.GetTempPath(), "Orbit_FSTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_testRoot);
        _service = new FileSystemService(new[] { _testRoot });
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_testRoot))
            {
                Directory.Delete(_testRoot, true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task CreateDirectory_CreatesNewDirectoryAndNestedDirectories()
    {
        var res = await _service.CreateDirectoryAsync("desktop", "TestFolder/NestedSubFolder");

        Assert.True(res.Success);
        Assert.NotNull(res.TargetPath);
        Assert.True(Directory.Exists(res.TargetPath));
    }

    [Fact]
    public async Task CreateDirectory_IdempotentWhenAlreadyExists()
    {
        var res1 = await _service.CreateDirectoryAsync("desktop", "ExistingFolder");
        Assert.True(res1.Success);

        var res2 = await _service.CreateDirectoryAsync("desktop", "ExistingFolder");
        Assert.True(res2.Success);
        Assert.Contains("already exists", res2.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DirectoryExists_ReturnsCorrectState()
    {
        await _service.CreateDirectoryAsync("desktop", "CheckFolder");

        var existsRes = await _service.DirectoryExistsAsync("desktop", "CheckFolder");
        var notExistsRes = await _service.DirectoryExistsAsync("desktop", "NoSuchFolder");

        Assert.True(existsRes.Success);
        Assert.Contains("exists", existsRes.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("does not exist", existsRes.Message, StringComparison.OrdinalIgnoreCase);

        Assert.True(notExistsRes.Success);
        Assert.Contains("does not exist", notExistsRes.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CreateFile_CreatesEmptyAndWithContent()
    {
        var res1 = await _service.CreateFileAsync("desktop", "empty.txt");
        Assert.True(res1.Success);
        Assert.True(File.Exists(res1.TargetPath!));
        Assert.Equal(string.Empty, await File.ReadAllTextAsync(res1.TargetPath!));

        string content = "Hello World! Difference between UDP and TCP";
        var res2 = await _service.CreateFileAsync("desktop", "Nested/doc.txt", content);
        Assert.True(res2.Success);
        Assert.True(File.Exists(res2.TargetPath!));
        Assert.Equal(content, await File.ReadAllTextAsync(res2.TargetPath!));
    }

    [Fact]
    public async Task CreateFile_FailsOnCollisionWithoutOverwrite()
    {
        await _service.CreateFileAsync("desktop", "collision.txt", "Original");

        var failRes = await _service.CreateFileAsync("desktop", "collision.txt", "New Content", overwrite: false);
        Assert.False(failRes.Success);
        Assert.Equal("FileExistsCollision", failRes.Error);
        Assert.Equal("Original", await File.ReadAllTextAsync(failRes.TargetPath!));

        var overwriteRes = await _service.CreateFileAsync("desktop", "collision.txt", "New Content", overwrite: true);
        Assert.True(overwriteRes.Success);
        Assert.Equal("New Content", await File.ReadAllTextAsync(overwriteRes.TargetPath!));
    }

    [Fact]
    public async Task ReadFile_ReadsExactContentOrReportsMissing()
    {
        string expected = "Sample text for Orbit testing";
        await _service.CreateFileAsync("desktop", "read_test.txt", expected);

        var readRes = await _service.ReadFileAsync("desktop", "read_test.txt");
        Assert.True(readRes.Success);
        Assert.Equal(expected, readRes.Content);

        var missingRes = await _service.ReadFileAsync("desktop", "non_existent.txt");
        Assert.False(missingRes.Success);
        Assert.Equal("FileNotFound", missingRes.Error);
    }

    [Fact]
    public async Task AppendToFile_AppendsTextSuccessfully()
    {
        await _service.CreateFileAsync("desktop", "append_test.txt", "Line 1\n");

        var appendRes = await _service.AppendToFileAsync("desktop", "append_test.txt", "Line 2\n");
        Assert.True(appendRes.Success);

        string full = await File.ReadAllTextAsync(appendRes.TargetPath!);
        Assert.Equal("Line 1\nLine 2\n", full);
    }

    [Fact]
    public async Task ListDirectory_ListsFilesAndFolders()
    {
        await _service.CreateDirectoryAsync("desktop", "ListTest/FolderA");
        await _service.CreateFileAsync("desktop", "ListTest/File1.txt", "content");
        await _service.CreateFileAsync("desktop", "ListTest/File2.md", "content");

        var listRes = await _service.ListDirectoryAsync("desktop", "ListTest");
        Assert.True(listRes.Success);
        Assert.NotNull(listRes.Entries);
        Assert.Equal(3, listRes.Entries.Count);
        Assert.Contains("FolderA", listRes.Entries);
        Assert.Contains("File1.txt", listRes.Entries);
        Assert.Contains("File2.md", listRes.Entries);
    }

    [Fact]
    public async Task Security_PathTraversalIsProhibited()
    {
        var res1 = await _service.CreateDirectoryAsync("desktop", "../EscapedDir");
        Assert.False(res1.Success);
        Assert.Contains("traversal", res1.Message, StringComparison.OrdinalIgnoreCase);

        var res2 = await _service.CreateFileAsync("desktop", "Folder/../../EscapedFile.txt", "danger");
        Assert.False(res2.Success);
        Assert.Contains("traversal", res2.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Security_DangerousExtensionsAreBlocked()
    {
        var resExe = await _service.CreateFileAsync("desktop", "malicious.exe", "binary");
        Assert.False(resExe.Success);
        Assert.Contains("prohibited", resExe.Message, StringComparison.OrdinalIgnoreCase);

        var resBat = await _service.CreateFileAsync("desktop", "run.bat", "echo hi");
        Assert.False(resBat.Success);
        Assert.Contains("prohibited", resBat.Message, StringComparison.OrdinalIgnoreCase);

        var resPs1 = await _service.CreateFileAsync("desktop", "script.ps1", "Get-Process");
        Assert.False(resPs1.Success);
        Assert.Contains("prohibited", resPs1.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Security_SupportedFormatsAreAllowed()
    {
        string[] formats = { "code.c", "main.cpp", "script.py", "app.js", "style.css", "page.html", "data.json", "config.xml", "program.cs" };

        foreach (var file in formats)
        {
            var res = await _service.CreateFileAsync("desktop", file, "// test code");
            Assert.True(res.Success, $"Format {file} should be permitted.");
        }
    }

    [Fact]
    public async Task CreateFile_ResolvesSubdirectoryInLocation()
    {
        await _service.CreateDirectoryAsync("desktop", "SubDir");
        var res = await _service.CreateFileAsync("Desktop/SubDir", "hello.txt", "content");

        Assert.True(res.Success);
        Assert.NotNull(res.TargetPath);
        Assert.True(File.Exists(res.TargetPath));
        Assert.Equal("content", await File.ReadAllTextAsync(res.TargetPath));
    }

    [Fact]
    public async Task FileSystemCommandHandler_ExecutesIntentSuccessfully()
    {
        var handler = new FileSystemCommandHandler(_service);
        var action = new FileSystemAction(FileSystemOperationType.CreateDirectory, "desktop", "HandlerTestFolder");
        var intent = new CommandIntent(CommandType.FileSystem, "create folder HandlerTestFolder on desktop", 0.95f, FileSystemData: action);

        var res = await handler.ExecuteAsync(intent);

        Assert.True(res.Success);
        Assert.NotNull(res.Detail);
        Assert.True(Directory.Exists(res.Detail));
    }

    [Fact]
    public async Task ListDirectory_WithEmptyPathAndDesktopLocation_ResolvesSuccessfully()
    {
        var res = await _service.ListDirectoryAsync("desktop", string.Empty);
        Assert.True(res.Success);
        Assert.NotNull(res.Entries);
        Assert.NotNull(res.TargetPath);
        Assert.Contains(Path.GetFileName(_testRoot), res.TargetPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListDirectory_WithEmptyLocationAndDesktopPath_ResolvesSuccessfully()
    {
        var res = await _service.ListDirectoryAsync(string.Empty, "desktop");
        Assert.True(res.Success);
        Assert.NotNull(res.Entries);
        Assert.NotNull(res.TargetPath);
    }

    [Fact]
    public void ValidateAndResolvePath_RejectsBothEmptyLocationAndPath()
    {
        var (isAllowed, canonical, error) = _service.ValidateAndResolvePath(string.Empty, string.Empty);
        Assert.False(isAllowed);
        Assert.Equal("Path cannot be empty.", error);
    }

    [Fact]
    public void ValidateAndResolvePath_RejectsPathTraversalInLocation()
    {
        var (isAllowed, canonical, error) = _service.ValidateAndResolvePath("desktop/../sensitive", "file.txt");
        Assert.False(isAllowed);
        Assert.Contains("traversal", error, StringComparison.OrdinalIgnoreCase);
    }
}
