using System.Text.RegularExpressions;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Repository;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.application.Services
{
    public interface IBlogService
    {
        Task<IReadOnlyList<BlogPostDto>> ListAsync(bool publishedOnly, CancellationToken cancellationToken = default);
        Task<BlogPostDto> GetPublishedAsync(string slug, CancellationToken cancellationToken = default);
        Task<BlogPostDto> CreateAsync(SaveBlogPostRequest request, CancellationToken cancellationToken = default);
        Task<BlogPostDto> UpdateAsync(Guid id, SaveBlogPostRequest request, CancellationToken cancellationToken = default);
        Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);
    }

    public partial class BlogService : IBlogService
    {
        private readonly IUnitOfWork _unitOfWork;

        public BlogService(IUnitOfWork unitOfWork) => _unitOfWork = unitOfWork;

        private IRepository<BlogPost> Posts => _unitOfWork.Repository<BlogPost>();

        public async Task<IReadOnlyList<BlogPostDto>> ListAsync(bool publishedOnly, CancellationToken cancellationToken = default)
        {
            var query = Posts.Query();
            if (publishedOnly)
            {
                var now = DateTime.UtcNow;
                query = query.Where(p => p.Published && (p.PublishAtUtc == null || p.PublishAtUtc <= now));
            }
            var posts = await query.ToListAsync(cancellationToken);
            return posts.OrderByDescending(p => p.PublishAtUtc ?? p.CreatedAtUtc).Select(ToDto).ToList();
        }

        public async Task<BlogPostDto> GetPublishedAsync(string slug, CancellationToken cancellationToken = default)
        {
            var now = DateTime.UtcNow;
            var post = await Posts.FirstOrDefaultAsync(
                p => p.Slug == slug && p.Published && (p.PublishAtUtc == null || p.PublishAtUtc <= now), cancellationToken)
                ?? throw new NotFoundException("That article is not available.");
            return ToDto(post);
        }

        public async Task<BlogPostDto> CreateAsync(SaveBlogPostRequest request, CancellationToken cancellationToken = default)
        {
            var post = new BlogPost();
            await ApplyAsync(post, request, cancellationToken);
            await Posts.AddAsync(post, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToDto(post);
        }

        public async Task<BlogPostDto> UpdateAsync(Guid id, SaveBlogPostRequest request, CancellationToken cancellationToken = default)
        {
            var post = await FindAsync(id, cancellationToken);
            await ApplyAsync(post, request, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return ToDto(post);
        }

        public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            Posts.Remove(await FindAsync(id, cancellationToken));
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        private async Task<BlogPost> FindAsync(Guid id, CancellationToken cancellationToken) =>
            await Posts.FirstOrDefaultAsync(p => p.Id == id, cancellationToken)
                ?? throw new NotFoundException("That post no longer exists.");

        private async Task ApplyAsync(BlogPost post, SaveBlogPostRequest request, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(request.Title) || string.IsNullOrWhiteSpace(request.Content))
                throw new DomainValidationException("A post needs a title and some content.");

            var slug = Slugify(string.IsNullOrWhiteSpace(request.Slug) ? request.Title : request.Slug);
            if (slug.Length == 0) throw new DomainValidationException("Add a URL slug using English letters or numbers.");
            if (await Posts.ExistsAsync(p => p.Slug == slug && p.Id != post.Id, cancellationToken))
                throw new ConflictException("Another post already uses that URL. Change the slug.");

            post.Title = request.Title.Trim();
            post.Slug = slug;
            post.Category = Clean(request.Category);
            post.Excerpt = Clean(request.Excerpt);
            post.Content = request.Content.Trim();
            post.CoverImage = Clean(request.CoverImage);
            post.SeoTitle = Clean(request.SeoTitle);
            post.SeoDescription = Clean(request.SeoDescription);
            post.FocusKeyword = Clean(request.FocusKeyword);
            post.NoIndex = request.NoIndex;
            post.Published = request.Published;
            // A published post always has a date, so the blog can sort and show it.
            post.PublishAtUtc = request.PublishAtUtc?.ToUniversalTime() ?? (request.Published ? post.PublishAtUtc ?? DateTime.UtcNow : null);
        }

        public static string Slugify(string value)
        {
            var slug = NotAllowed().Replace(value.ToLowerInvariant(), "-").Trim('-');
            return slug.Length <= 80 ? slug : slug[..80].Trim('-');
        }

        [GeneratedRegex("[^a-z0-9]+")]
        private static partial Regex NotAllowed();

        private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        private static BlogPostDto ToDto(BlogPost p) => new()
        {
            Id = p.Id,
            Title = p.Title,
            Slug = p.Slug,
            Category = p.Category,
            Excerpt = p.Excerpt,
            Content = p.Content,
            CoverImage = p.CoverImage,
            SeoTitle = p.SeoTitle,
            SeoDescription = p.SeoDescription,
            FocusKeyword = p.FocusKeyword,
            NoIndex = p.NoIndex,
            Published = p.Published,
            PublishAtUtc = p.PublishAtUtc,
            CreatedAtUtc = p.CreatedAtUtc,
            UpdatedAtUtc = p.UpdatedAtUtc,
        };
    }
}
