using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OpenDeepWiki.EFCore;
using OpenDeepWiki.Entities;
using OpenDeepWiki.Models;
using OpenDeepWiki.Services.Auth;

namespace OpenDeepWiki.Services.Repositories;

[MiniApi(Route = "/api/v1/repositories")]
[Tags("Repositories")]
public class RepositoryService(
    IContext context,
    IGitPlatformService gitPlatformService,
    IUserContext userContext,
    RepositoryProcessingSignal? processingSignal = null)
{
    [HttpPost("/submit")]
    public async Task<Repository> SubmitAsync([FromBody] RepositorySubmitRequest request)
    {
        var currentUserId = userContext.UserId;
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            throw new UnauthorizedAccessException("User not logged in");
        }

        if (!request.IsPublic && string.IsNullOrWhiteSpace(request.AuthAccount) && string.IsNullOrWhiteSpace(request.AuthPassword))
        {
            throw new InvalidOperationException("Private repositories require authentication credentials");
        }

        // Check if a duplicate repository already exists (same GitUrl + BranchName)
        var exists = await context.Repositories
            .AsNoTracking()
            .Where(r => r.GitUrl == request.GitUrl && !r.IsDeleted)
            .Join(context.RepositoryBranches, r => r.Id, b => b.RepositoryId, (r, b) => b)
            .AnyAsync(b => b.BranchName == request.BranchName);

        if (exists)
        {
            throw new InvalidOperationException("A repository with the same branch already exists");
        }

        // A previously deleted repository is only soft-deleted, but the unique index on
        // (OwnerUserId, OrgName, RepoName) does not exclude soft-deleted rows. Purge any such
        // tombstone (and leftover children) so re-submitting the same repository succeeds.
        var tombstones = await context.Repositories
            .Where(r => r.IsDeleted
                        && r.OwnerUserId == currentUserId
                        && r.OrgName == request.OrgName
                        && r.RepoName == request.RepoName)
            .ToListAsync();

        if (tombstones.Count > 0)
        {
            var tombstoneIds = tombstones.Select(r => r.Id).ToList();

            var staleBranches = await context.RepositoryBranches
                .Where(b => tombstoneIds.Contains(b.RepositoryId))
                .ToListAsync();
            var staleBranchIds = staleBranches.Select(b => b.Id).ToList();

            var staleLanguages = await context.BranchLanguages
                .Where(l => staleBranchIds.Contains(l.RepositoryBranchId))
                .ToListAsync();

            var staleLanguageIds = staleLanguages.Select(l => l.Id).ToList();

            var staleCatalogs = await context.DocCatalogs
                .Where(c => staleLanguageIds.Contains(c.BranchLanguageId))
                .ToListAsync();

            // Break DocCatalog self-referencing foreign keys to avoid SQLite ON DELETE RESTRICT errors
            foreach (var c in staleCatalogs) c.ParentId = null;

            var staleDocFiles = await context.DocFiles
                .Where(f => staleLanguageIds.Contains(f.BranchLanguageId))
                .ToListAsync();

            var staleLogs = await context.RepositoryProcessingLogs
                .Where(log => tombstoneIds.Contains(log.RepositoryId))
                .ToListAsync();

            var staleBookmarks = await context.UserBookmarks
                .Where(b => tombstoneIds.Contains(b.RepositoryId))
                .ToListAsync();

            var staleSubscriptions = await context.UserSubscriptions
                .Where(s => tombstoneIds.Contains(s.RepositoryId))
                .ToListAsync();

            var staleAssignments = await context.RepositoryAssignments
                .Where(a => tombstoneIds.Contains(a.RepositoryId))
                .ToListAsync();

            var staleActivities = await context.UserActivities
                .Where(a => a.RepositoryId != null && tombstoneIds.Contains(a.RepositoryId))
                .ToListAsync();

            var staleDislikes = await context.UserDislikes
                .Where(d => tombstoneIds.Contains(d.RepositoryId))
                .ToListAsync();

            var staleUpdateTasks = await context.IncrementalUpdateTasks
                .Where(t => tombstoneIds.Contains(t.RepositoryId))
                .ToListAsync();

            var staleTranslationTasks = await context.TranslationTasks
                .Where(t => tombstoneIds.Contains(t.RepositoryId))
                .ToListAsync();

            var staleTokenUsages = await context.TokenUsages
                .Where(t => t.RepositoryId != null && tombstoneIds.Contains(t.RepositoryId))
                .ToListAsync();

            context.DocCatalogs.RemoveRange(staleCatalogs);
            context.DocFiles.RemoveRange(staleDocFiles);
            context.BranchLanguages.RemoveRange(staleLanguages);
            context.RepositoryBranches.RemoveRange(staleBranches);
            context.RepositoryProcessingLogs.RemoveRange(staleLogs);
            context.UserBookmarks.RemoveRange(staleBookmarks);
            context.UserSubscriptions.RemoveRange(staleSubscriptions);
            context.RepositoryAssignments.RemoveRange(staleAssignments);
            context.UserActivities.RemoveRange(staleActivities);
            context.UserDislikes.RemoveRange(staleDislikes);
            context.IncrementalUpdateTasks.RemoveRange(staleUpdateTasks);
            context.TranslationTasks.RemoveRange(staleTranslationTasks);
            context.TokenUsages.RemoveRange(staleTokenUsages);
            context.Repositories.RemoveRange(tombstones);
            await context.SaveChangesAsync();
        }

        // Get star and fork counts for public repositories
        int starCount = 0;
        int forkCount = 0;
        
        if (string.IsNullOrWhiteSpace(request.AuthPassword) && IsPublicPlatform(request.GitUrl))
        {
            var stats = await gitPlatformService.GetRepoStatsAsync(request.GitUrl);
            if (stats != null)
            {
                starCount = stats.StarCount;
                forkCount = stats.ForkCount;
            }
        }

        var repositoryId = Guid.NewGuid().ToString();
        var repository = new Repository
        {
            Id = repositoryId,
            OwnerUserId = currentUserId,
            GitUrl = request.GitUrl,
            RepoName = request.RepoName,
            OrgName = request.OrgName,
            AuthAccount = request.AuthAccount,
            AuthPassword = request.AuthPassword,
            IsPublic = request.IsPublic,
            Status = RepositoryStatus.Pending,
            StarCount = starCount,
            ForkCount = forkCount
        };

        var branchId = Guid.NewGuid().ToString();
        var branch = new RepositoryBranch
        {
            Id = branchId,
            RepositoryId = repositoryId,
            BranchName = request.BranchName
        };

        var language = new BranchLanguage
        {
            Id = Guid.NewGuid().ToString(),
            RepositoryBranchId = branchId,
            LanguageCode = request.LanguageCode,
            UpdateSummary = string.Empty,
            IsDefault = true // First language submitted is the default
        };

        context.Repositories.Add(repository);
        context.RepositoryBranches.Add(branch);
        context.BranchLanguages.Add(language);

        await context.SaveChangesAsync();
        processingSignal?.Notify();
        return repository;
    }

    [HttpPost("/assign")]
    public async Task<RepositoryAssignment> AssignAsync([FromBody] RepositoryAssignRequest request)
    {
        var repository = await context.Repositories
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == request.RepositoryId);

        if (repository is null)
        {
            throw new InvalidOperationException("Repository not found");
        }

        var assignment = new RepositoryAssignment
        {
            Id = Guid.NewGuid().ToString(),
            RepositoryId = request.RepositoryId,
            DepartmentId = request.DepartmentId,
            AssigneeUserId = request.AssigneeUserId
        };

        context.RepositoryAssignments.Add(assignment);
        await context.SaveChangesAsync();
        return assignment;
    }

    /// <summary>
    /// Gets the repository list (with status).
    /// </summary>
    [HttpGet("/list")]
    public async Task<RepositoryListResponse> GetListAsync(
        [FromQuery] bool? isPublic = null,
        [FromQuery] string? keyword = null,
        [FromQuery] string? language = null,
        [FromQuery] string? ownerId = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortOrder = null,
        [FromQuery] RepositoryStatus? status = null)
    {
        var query = context.Repositories.AsNoTracking().Where(r => !r.IsDeleted);

        if (!string.IsNullOrWhiteSpace(ownerId))
        {
            query = query.Where(r => r.OwnerUserId == ownerId);
        }

        if (status.HasValue)
        {
            query = query.Where(r => r.Status == status.Value);
        }

        if (isPublic.HasValue)
        {
            query = query.Where(r => r.IsPublic == isPublic.Value);
        }

        if (!string.IsNullOrWhiteSpace(keyword))
        {
            var lowerKeyword = keyword.ToLower();
            query = query.Where(r => 
                r.OrgName.ToLower().Contains(lowerKeyword) || 
                r.RepoName.ToLower().Contains(lowerKeyword));
        }

        if (!string.IsNullOrWhiteSpace(language))
        {
            query = query.Where(r => r.PrimaryLanguage == language);
        }

        var total = await query.CountAsync();

        // Sort
        IOrderedQueryable<Repository> orderedQuery;
        var isDesc = string.IsNullOrWhiteSpace(sortOrder) || sortOrder.Equals("desc", StringComparison.OrdinalIgnoreCase);
        
        if (sortBy?.Equals("updatedAt", StringComparison.OrdinalIgnoreCase) == true)
        {
            orderedQuery = isDesc ? query.OrderByDescending(r => r.UpdatedAt) : query.OrderBy(r => r.UpdatedAt);
        }
        else if (sortBy?.Equals("status", StringComparison.OrdinalIgnoreCase) == true)
        {
            // Status sort priority: Processing(1) > Pending(0) > Completed(2) > Failed(3)
            // Custom sort weights
            orderedQuery = query.OrderBy(r => 
                r.Status == RepositoryStatus.Processing ? 0 :
                r.Status == RepositoryStatus.Pending ? 1 :
                r.Status == RepositoryStatus.Completed ? 2 : 3)
                .ThenByDescending(r => r.CreatedAt);
        }
        else
        {
            orderedQuery = isDesc ? query.OrderByDescending(r => r.CreatedAt) : query.OrderBy(r => r.CreatedAt);
        }

        var repositories = await orderedQuery
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        return new RepositoryListResponse
        {
            Total = total,
            Items = repositories.Select(r => new RepositoryItemResponse
            {
                Id = r.Id,
                OrgName = r.OrgName,
                RepoName = r.RepoName,
                GitUrl = r.GitUrl,
                Status = r.Status,
                IsPublic = r.IsPublic,
                HasPassword = !string.IsNullOrWhiteSpace(r.AuthPassword),
                CreatedAt = r.CreatedAt,
                UpdatedAt = r.UpdatedAt,
                StarCount = r.StarCount,
                ForkCount = r.ForkCount,
                PrimaryLanguage = r.PrimaryLanguage
            }).ToList()
        };
    }

    /// <summary>
    /// Updates repository visibility.
    /// </summary>
    [HttpPost("/visibility")]
    public async Task<IResult> UpdateVisibilityAsync([FromBody] UpdateVisibilityRequest request)
    {
        try
        {
            var currentUserId = userContext.UserId;
            if (string.IsNullOrWhiteSpace(currentUserId))
            {
                return Results.Json(new UpdateVisibilityResponse
                {
                    Id = request.RepositoryId,
                    IsPublic = request.IsPublic,
                    Success = false,
                    ErrorMessage = "User not logged in"
                }, statusCode: StatusCodes.Status401Unauthorized);
            }

            // Find repository
            var repository = await context.Repositories
                .FirstOrDefaultAsync(item => item.Id == request.RepositoryId);

            // Repository not found
            if (repository is null)
            {
                return Results.NotFound(new UpdateVisibilityResponse
                {
                    Id = request.RepositoryId,
                    IsPublic = request.IsPublic,
                    Success = false,
                    ErrorMessage = "Repository not found"
                });
            }

            // Verify ownership
            if (repository.OwnerUserId != currentUserId)
            {
                return Results.Json(new UpdateVisibilityResponse
                {
                    Id = request.RepositoryId,
                    IsPublic = repository.IsPublic,
                    Success = false,
                    ErrorMessage = "No permission to modify this repository"
                }, statusCode: StatusCodes.Status403Forbidden);
            }

            // Repositories without credentials cannot be set to private
            if (!request.IsPublic && string.IsNullOrWhiteSpace(repository.AuthPassword))
            {
                return Results.BadRequest(new UpdateVisibilityResponse
                {
                    Id = request.RepositoryId,
                    IsPublic = repository.IsPublic,
                    Success = false,
                    ErrorMessage = "Private repositories require authentication credentials"
                });
            }

            // Update visibility
            repository.IsPublic = request.IsPublic;
            await context.SaveChangesAsync();

            return Results.Ok(new UpdateVisibilityResponse
            {
                Id = repository.Id,
                IsPublic = repository.IsPublic,
                Success = true,
                ErrorMessage = null
            });
        }
        catch (Exception)
        {
            return Results.Json(new UpdateVisibilityResponse
            {
                Id = request.RepositoryId,
                IsPublic = request.IsPublic,
                Success = false,
                ErrorMessage = "Internal server error"
            }, statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    /// <summary>
    /// Checks if the URL belongs to a public platform that supports stats.
    /// </summary>
    private static bool IsPublicPlatform(string gitUrl)
    {
        try
        {
            var uri = new Uri(gitUrl);
            var host = uri.Host.ToLowerInvariant();
            return host is "github.com" or "gitee.com" or "gitlab.com";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Regenerates repository documentation.
    /// </summary>
    [HttpPost("/regenerate")]
    public async Task<RegenerateResponse> RegenerateAsync([FromBody] RegenerateRequest request)
    {
        var currentUserId = userContext.UserId;
        if (string.IsNullOrWhiteSpace(currentUserId))
        {
            return new RegenerateResponse
            {
                Success = false,
                ErrorMessage = "User not logged in"
            };
        }

        var repository = await context.Repositories
            .FirstOrDefaultAsync(item => item.OrgName == request.Owner && item.RepoName == request.Repo);

        if (repository is null)
        {
            return new RegenerateResponse
            {
                Success = false,
                ErrorMessage = "Repository not found"
            };
        }

        // Verify ownership
        if (repository.OwnerUserId != currentUserId)
        {
            return new RegenerateResponse
            {
                Success = false,
                ErrorMessage = "No permission to operate on this repository"
            };
        }

        // Only failed or completed repositories can be regenerated
        if (repository.Status != RepositoryStatus.Failed && repository.Status != RepositoryStatus.Completed)
        {
            return new RegenerateResponse
            {
                Success = false,
                ErrorMessage = "Repository is being processed, cannot regenerate"
            };
        }

        // Get all branch language IDs for this repository
        var branchLanguageIds = await context.RepositoryBranches
            .Where(b => b.RepositoryId == repository.Id)
            .Join(context.BranchLanguages, b => b.Id, l => l.RepositoryBranchId, (b, l) => l.Id)
            .ToListAsync();

        // Clear previously generated document catalogs
        var oldCatalogs = await context.DocCatalogs
            .Where(c => branchLanguageIds.Contains(c.BranchLanguageId))
            .ToListAsync();

        // Break self-referencing foreign keys to avoid SQLite ON DELETE RESTRICT errors
        foreach (var c in oldCatalogs) c.ParentId = null;

        // Clear associated document files directly by language ID
        var oldDocFiles = await context.DocFiles
            .Where(f => branchLanguageIds.Contains(f.BranchLanguageId))
            .ToListAsync();

        // Clear document catalogs
        if (oldCatalogs.Count > 0)
        {
            context.DocCatalogs.RemoveRange(oldCatalogs);
        }

        // Clear document files
        if (oldDocFiles.Count > 0)
        {
            context.DocFiles.RemoveRange(oldDocFiles);
        }

        // Clear previous processing logs
        var oldLogs = await context.RepositoryProcessingLogs
            .Where(log => log.RepositoryId == repository.Id)
            .ToListAsync();
        
        if (oldLogs.Count > 0)
        {
            context.RepositoryProcessingLogs.RemoveRange(oldLogs);
        }

        // Reset status to Pending, wake the Worker immediately
        repository.Status = RepositoryStatus.Pending;
        await context.SaveChangesAsync();
        processingSignal?.Notify();

        return new RegenerateResponse
        {
            Success = true
        };
    }

    /// <summary>
    /// Gets the branches of a repository (from Git platform API).
    /// </summary>
    [HttpGet("/branches")]
    public async Task<GitBranchesResponse> GetBranchesAsync([FromQuery] string gitUrl)
    {
        if (string.IsNullOrWhiteSpace(gitUrl))
        {
            return new GitBranchesResponse
            {
                Branches = [],
                DefaultBranch = null,
                IsSupported = false
            };
        }

        var result = await gitPlatformService.GetBranchesAsync(gitUrl);
        
        return new GitBranchesResponse
        {
            Branches = result.Branches.Select(b => new GitBranchItem
            {
                Name = b.Name,
                IsDefault = b.IsDefault
            }).ToList(),
            DefaultBranch = result.DefaultBranch,
            IsSupported = result.IsSupported
        };
    }

    /// <summary>
    /// Deletes a repository and all its associated data (soft-delete).
    /// </summary>
    [HttpDelete("/{id}")]
    public async Task<IResult> DeleteAsync(string id)
    {
        var currentUserId = userContext.UserId;

        // Find repository
        var repository = await context.Repositories
            .FirstOrDefaultAsync(item => item.Id == id && !item.IsDeleted);

        if (repository is null)
        {
            return Results.NotFound(new { success = false, message = "Repository not found" });
        }

        // Verify ownership (skip if no owner set — e.g., local repos)
        if (!string.IsNullOrWhiteSpace(repository.OwnerUserId) &&
            !string.IsNullOrWhiteSpace(currentUserId) &&
            repository.OwnerUserId != currentUserId)
        {
            return Results.Json(new { success = false, message = "No permission to delete this repository" },
                statusCode: StatusCodes.Status403Forbidden);
        }

        // Get all branch IDs for cleanup
        var branchIds = await context.RepositoryBranches
            .Where(b => b.RepositoryId == repository.Id)
            .Select(b => b.Id)
            .ToListAsync();

        // Get all branch language IDs
        var branchLanguageIds = await context.BranchLanguages
            .Where(l => branchIds.Contains(l.RepositoryBranchId))
            .Select(l => l.Id)
            .ToListAsync();

        // Clear document catalogs and doc files
        if (branchLanguageIds.Count > 0)
        {
            var catalogs = await context.DocCatalogs
                .Where(c => branchLanguageIds.Contains(c.BranchLanguageId))
                .ToListAsync();

            // Break self-referencing foreign keys to avoid SQLite ON DELETE RESTRICT errors
            foreach (var c in catalogs) c.ParentId = null;

            var docFiles = await context.DocFiles
                .Where(f => branchLanguageIds.Contains(f.BranchLanguageId))
                .ToListAsync();

            if (catalogs.Count > 0)
                context.DocCatalogs.RemoveRange(catalogs);

            if (docFiles.Count > 0)
                context.DocFiles.RemoveRange(docFiles);

            // Clear branch languages
            var languages = await context.BranchLanguages
                .Where(l => branchIds.Contains(l.RepositoryBranchId))
                .ToListAsync();
            if (languages.Count > 0)
                context.BranchLanguages.RemoveRange(languages);
        }

        // Clear branches
        var branches = await context.RepositoryBranches
            .Where(b => b.RepositoryId == repository.Id)
            .ToListAsync();
        if (branches.Count > 0)
            context.RepositoryBranches.RemoveRange(branches);

        // Clear processing logs
        var logs = await context.RepositoryProcessingLogs
            .Where(log => log.RepositoryId == repository.Id)
            .ToListAsync();
        if (logs.Count > 0)
            context.RepositoryProcessingLogs.RemoveRange(logs);

        // Clear additional related entities
        var bookmarks = await context.UserBookmarks.Where(b => b.RepositoryId == repository.Id).ToListAsync();
        if (bookmarks.Count > 0) context.UserBookmarks.RemoveRange(bookmarks);

        var subscriptions = await context.UserSubscriptions.Where(s => s.RepositoryId == repository.Id).ToListAsync();
        if (subscriptions.Count > 0) context.UserSubscriptions.RemoveRange(subscriptions);

        var assignments = await context.RepositoryAssignments.Where(a => a.RepositoryId == repository.Id).ToListAsync();
        if (assignments.Count > 0) context.RepositoryAssignments.RemoveRange(assignments);

        var activities = await context.UserActivities.Where(a => a.RepositoryId == repository.Id).ToListAsync();
        if (activities.Count > 0) context.UserActivities.RemoveRange(activities);

        var dislikes = await context.UserDislikes.Where(d => d.RepositoryId == repository.Id).ToListAsync();
        if (dislikes.Count > 0) context.UserDislikes.RemoveRange(dislikes);

        var updateTasks = await context.IncrementalUpdateTasks.Where(t => t.RepositoryId == repository.Id).ToListAsync();
        if (updateTasks.Count > 0) context.IncrementalUpdateTasks.RemoveRange(updateTasks);

        var translationTasks = await context.TranslationTasks.Where(t => t.RepositoryId == repository.Id).ToListAsync();
        if (translationTasks.Count > 0) context.TranslationTasks.RemoveRange(translationTasks);

        var tokenUsages = await context.TokenUsages.Where(t => t.RepositoryId == repository.Id).ToListAsync();
        if (tokenUsages.Count > 0) context.TokenUsages.RemoveRange(tokenUsages);

        // Soft-delete the repository
        repository.IsDeleted = true;
        await context.SaveChangesAsync();

        return Results.Ok(new { success = true, message = "Repository deleted" });
    }
}
