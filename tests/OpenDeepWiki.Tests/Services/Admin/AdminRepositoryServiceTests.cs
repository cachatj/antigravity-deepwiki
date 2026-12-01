using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Services.Admin;
using OpenDeepWiki.Sqlite;
using Xunit;

namespace OpenDeepWiki.Tests.Services.Admin;

public class AdminRepositoryServiceTests
{
    [Fact]
    public async Task RegenerateRepositoryAsync_WithParentChildDocCatalogs_SucceedsOnSqlite()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();

        var options = new DbContextOptionsBuilder<SqliteDbContext>()
            .UseSqlite(connection)
            .Options;

        await using var context = new SqliteDbContext(options);
        await context.Database.EnsureCreatedAsync();

        var userId = Guid.NewGuid().ToString();
        var repoId = Guid.NewGuid().ToString();
        var branchId = Guid.NewGuid().ToString();
        var langId = Guid.NewGuid().ToString();
        var parentDocFileId = Guid.NewGuid().ToString();
        var childDocFileId = Guid.NewGuid().ToString();
        var parentCatalogId = Guid.NewGuid().ToString();
        var childCatalogId = Guid.NewGuid().ToString();
        var deletedChildCatalogId = Guid.NewGuid().ToString();

        context.Users.Add(new User
        {
            Id = userId,
            Name = "testuser",
            Email = "test@example.com"
        });

        context.Repositories.Add(new Repository
        {
            Id = repoId,
            OwnerUserId = userId,
            GitUrl = "https://github.com/test/repo.git",
            OrgName = "test",
            RepoName = "repo",
            Status = RepositoryStatus.Completed
        });

        context.RepositoryBranches.Add(new RepositoryBranch
        {
            Id = branchId,
            RepositoryId = repoId,
            BranchName = "main"
        });

        context.BranchLanguages.Add(new BranchLanguage
        {
            Id = langId,
            RepositoryBranchId = branchId,
            LanguageCode = "en"
        });

        context.DocFiles.AddRange(
            new DocFile
            {
                Id = parentDocFileId,
                BranchLanguageId = langId,
                Content = "# Overview"
            },
            new DocFile
            {
                Id = childDocFileId,
                BranchLanguageId = langId,
                Content = "# Architecture"
            });

        context.DocCatalogs.AddRange(
            new DocCatalog
            {
                Id = parentCatalogId,
                BranchLanguageId = langId,
                Title = "Overview",
                Path = "1-overview",
                Order = 1,
                DocFileId = parentDocFileId
            },
            new DocCatalog
            {
                Id = childCatalogId,
                BranchLanguageId = langId,
                ParentId = parentCatalogId,
                Title = "Architecture",
                Path = "1-overview/1.1-architecture",
                Order = 1,
                DocFileId = childDocFileId
            },
            new DocCatalog
            {
                Id = deletedChildCatalogId,
                BranchLanguageId = langId,
                ParentId = parentCatalogId,
                Title = "Deleted Child",
                Path = "1-overview/1.2-deleted",
                Order = 2,
                IsDeleted = true
            });

        context.RepositoryProcessingLogs.Add(new RepositoryProcessingLog
        {
            Id = Guid.NewGuid().ToString(),
            RepositoryId = repoId,
            Step = ProcessingStep.Catalog,
            Message = "Generated catalog"
        });

        await context.SaveChangesAsync();

        var service = new AdminRepositoryService(context, null!, null!, null!);

        var result = await service.RegenerateRepositoryAsync(repoId);

        Assert.True(result.Success);
        Assert.Equal("Full regeneration triggered", result.Message);

        var updatedRepo = await context.Repositories.FirstAsync(r => r.Id == repoId);
        Assert.Equal(RepositoryStatus.Pending, updatedRepo.Status);
        Assert.Empty(await context.DocCatalogs.Where(c => c.BranchLanguageId == langId).ToListAsync());
        Assert.Empty(await context.DocFiles.Where(f => f.BranchLanguageId == langId).ToListAsync());
        Assert.Empty(await context.RepositoryProcessingLogs.Where(l => l.RepositoryId == repoId).ToListAsync());
    }
}
