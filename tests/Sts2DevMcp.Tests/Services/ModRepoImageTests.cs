using Sts2DevMcp.Services;
using Xunit;

namespace Sts2DevMcp.Tests.Services;

/// <summary>A mod still carrying the boilerplate's thumbnail is recognized before it reaches the Workshop.</summary>
public sealed class ModRepoImageTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("sts2-image-").FullName;
    private readonly string _template;
    private readonly ModRepo _repo;

    public ModRepoImageTests()
    {
        File.WriteAllText(Path.Combine(_root, "MyMod.csproj"), "");
        File.WriteAllText(Path.Combine(_root, "MyMod.json"), "{}");
        Directory.CreateDirectory(Path.Combine(_root, "MyMod"));
        _template = Path.Combine(_root, "template.png");
        File.WriteAllBytes(_template, [1, 2, 3]);
        _repo = ModRepo.Open(_root);
    }

    public void Dispose() => Directory.Delete(_root, true);

    [Theory]
    [InlineData(new byte[] { 1, 2, 3 }, true)]
    [InlineData(new byte[] { 1, 2, 4 }, false)]
    [InlineData(new byte[] { 1, 2, 3, 4 }, false)]
    public void ComparesTheBytes(byte[] image, bool expected)
    {
        File.WriteAllBytes(_repo.ImagePath, image);
        Assert.Equal(expected, _repo.HasTemplateImage(_template));
    }

    [Fact]
    public void MissingFiles_AreNotTheTemplate()
    {
        Assert.False(_repo.HasTemplateImage(_template));
        File.WriteAllBytes(_repo.ImagePath, [1, 2, 3]);
        Assert.False(_repo.HasTemplateImage(Path.Combine(_root, "absent.png")));
    }
}
