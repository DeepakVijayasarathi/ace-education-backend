using System.Security;
using System.Text;
using iucs.ace.api.Auth;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Entities.Settings;
using iucs.ace.domain.Enums;
using iucs.ace.domain.Repository;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.api.Controllers
{
    /// <summary>What the public website reads. No login.</summary>
    [ApiController]
    [Route("api/public")]
    public class PublicBlogController : ControllerBase
    {
        private static readonly string[] Pages = ["/", "/courses", "/gallery", "/about", "/contact", "/enroll", "/blog"];

        private readonly IBlogService _blog;
        private readonly IUnitOfWork _unitOfWork;

        public PublicBlogController(IBlogService blog, IUnitOfWork unitOfWork)
        {
            _blog = blog;
            _unitOfWork = unitOfWork;
        }

        [HttpGet("blog")]
        public async Task<ActionResult<IReadOnlyList<BlogPostDto>>> List(CancellationToken cancellationToken) =>
            Ok(await _blog.ListAsync(publishedOnly: true, cancellationToken));

        [HttpGet("blog/{slug}")]
        public async Task<ActionResult<BlogPostDto>> Get(string slug, CancellationToken cancellationToken) =>
            Ok(await _blog.GetPublishedAsync(slug, cancellationToken));

        [HttpGet("blog/images/{id:guid}")]
        [ResponseCache(Duration = 86400)]
        public async Task<IActionResult> Image(Guid id, CancellationToken cancellationToken)
        {
            var image = await _unitOfWork.Repository<BlogImage>().GetByIdAsync(id, cancellationToken);
            return image is null ? NotFound() : File(image.Data, image.ContentType);
        }

        /// <summary>Addresses use the "seo.siteUrl" setting: the website's domain, not the API's.</summary>
        [HttpGet("sitemap.xml")]
        public async Task<IActionResult> Sitemap(CancellationToken cancellationToken)
        {
            var configured = await _unitOfWork.Repository<AppSetting>().Query()
                .Where(s => s.Key == "seo.siteUrl").Select(s => s.Value).FirstOrDefaultAsync(cancellationToken);
            var site = (string.IsNullOrWhiteSpace(configured) ? "https://aceeducations.com" : configured).TrimEnd('/');
            var posts = await _blog.ListAsync(publishedOnly: true, cancellationToken);

            var xml = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<urlset xmlns=\"http://www.sitemaps.org/schemas/sitemap/0.9\">\n");
            foreach (var page in Pages)
                xml.Append($"<url><loc>{SecurityElement.Escape(site + page)}</loc></url>\n");
            foreach (var post in posts.Where(p => !p.NoIndex))
                xml.Append($"<url><loc>{SecurityElement.Escape($"{site}/blog/{post.Slug}")}</loc><lastmod>{post.UpdatedAtUtc ?? post.CreatedAtUtc:yyyy-MM-dd}</lastmod></url>\n");
            xml.Append("</urlset>\n");
            return Content(xml.ToString(), "application/xml", Encoding.UTF8);
        }
    }

    /// <summary>Writing and publishing. Gated on the Settings module, like other website-wide content.</summary>
    [ApiController]
    [Route("api/blog")]
    public class BlogController : ControllerBase
    {
        private const int MaxImageBytes = 2 * 1024 * 1024;

        private readonly IBlogService _blog;
        private readonly IUnitOfWork _unitOfWork;

        public BlogController(IBlogService blog, IUnitOfWork unitOfWork)
        {
            _blog = blog;
            _unitOfWork = unitOfWork;
        }

        [HttpGet]
        [HasPermission(PermissionModule.Settings, PermissionAction.View)]
        public async Task<ActionResult<IReadOnlyList<BlogPostDto>>> List(CancellationToken cancellationToken) =>
            Ok(await _blog.ListAsync(publishedOnly: false, cancellationToken));

        [HttpPost]
        [HasPermission(PermissionModule.Settings, PermissionAction.Edit)]
        public async Task<ActionResult<BlogPostDto>> Create(SaveBlogPostRequest request, CancellationToken cancellationToken) =>
            Ok(await _blog.CreateAsync(request, cancellationToken));

        [HttpPut("{id:guid}")]
        [HasPermission(PermissionModule.Settings, PermissionAction.Edit)]
        public async Task<ActionResult<BlogPostDto>> Update(Guid id, SaveBlogPostRequest request, CancellationToken cancellationToken) =>
            Ok(await _blog.UpdateAsync(id, request, cancellationToken));

        [HttpDelete("{id:guid}")]
        [HasPermission(PermissionModule.Settings, PermissionAction.Edit)]
        public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
        {
            await _blog.DeleteAsync(id, cancellationToken);
            return NoContent();
        }

        [HttpPost("images")]
        [HasPermission(PermissionModule.Settings, PermissionAction.Edit)]
        [RequestSizeLimit(MaxImageBytes + 64 * 1024)]
        public async Task<IActionResult> Upload(IFormFile file, CancellationToken cancellationToken)
        {
            if (file.Length == 0 || file.Length > MaxImageBytes)
                return BadRequest(new { message = "Choose a picture up to 2 MB." });
            using var buffer = new MemoryStream();
            await file.CopyToAsync(buffer, cancellationToken);
            var data = buffer.ToArray();
            var type = ImageType(data);
            if (type is null) return BadRequest(new { message = "Use a JPG, PNG, WebP or GIF picture." });

            var image = new BlogImage { ContentType = type, Data = data };
            await _unitOfWork.Repository<BlogImage>().AddAsync(image, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
            return Ok(new { path = $"/api/public/blog/images/{image.Id}" });
        }

        /// <summary>Decided from the file's first bytes, never from the name or what the browser says.</summary>
        public static string? ImageType(byte[] data)
        {
            bool Starts(ReadOnlySpan<byte> magic, int at = 0) => data.Length >= at + magic.Length && data.AsSpan(at, magic.Length).SequenceEqual(magic);
            if (Starts([0xFF, 0xD8, 0xFF])) return "image/jpeg";
            if (Starts([0x89, 0x50, 0x4E, 0x47])) return "image/png";
            if (Starts("GIF8"u8)) return "image/gif";
            if (Starts("RIFF"u8) && Starts("WEBP"u8, 8)) return "image/webp";
            return null;
        }
    }
}
