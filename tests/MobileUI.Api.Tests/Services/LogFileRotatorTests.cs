using MobileUI.Api.Services;
using NUnit.Framework;

namespace MobileUI.Api.Tests.Services;

[TestFixture]
public class LogFileRotatorTests
{
    private string _dir = null!;

    [SetUp]
    public void Setup()
    {
        _dir = Path.Combine(TestContext.CurrentContext.TestDirectory, $"log_rotate_{Guid.NewGuid()}");
        Directory.CreateDirectory(_dir);
    }

    [TearDown]
    public void Cleanup()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    [Test]
    public void RotateOnFirstUse_ArchivesExistingFileWithTimestampSuffix()
    {
        var path = Path.Combine(_dir, $"audit_{Guid.NewGuid()}.log");
        File.WriteAllText(path, "previous run content");

        LogFileRotator.RotateOnFirstUse(path);

        Assert.That(File.Exists(path), Is.False);
        var archived = Directory.GetFiles(_dir);
        Assert.That(archived, Has.Length.EqualTo(1));
        Assert.That(File.ReadAllText(archived[0]), Is.EqualTo("previous run content"));
    }

    [Test]
    public void RotateOnFirstUse_NoExistingFile_DoesNotThrow()
    {
        var path = Path.Combine(_dir, $"audit_{Guid.NewGuid()}.log");

        Assert.DoesNotThrow(() => LogFileRotator.RotateOnFirstUse(path));
        Assert.That(File.Exists(path), Is.False);
    }

    [Test]
    public void RotateOnFirstUse_SecondCallSamePath_DoesNotArchiveAgain()
    {
        var path = Path.Combine(_dir, $"audit_{Guid.NewGuid()}.log");
        File.WriteAllText(path, "run 1 content");
        LogFileRotator.RotateOnFirstUse(path);

        File.WriteAllText(path, "run 1 content, written after rotation");
        LogFileRotator.RotateOnFirstUse(path);

        Assert.That(File.Exists(path), Is.True);
        Assert.That(File.ReadAllText(path), Is.EqualTo("run 1 content, written after rotation"));
        Assert.That(Directory.GetFiles(_dir), Has.Length.EqualTo(2));
    }
}
