using System.ComponentModel.DataAnnotations;
using iucs.ace.domain.Entities.Common;
using Microsoft.EntityFrameworkCore;

namespace iucs.ace.domain.Entities.Marketing
{
    /// <summary>An article on the public website. Visible once published and its publish time has passed.</summary>
    [Index(nameof(Slug), IsUnique = true)]
    public class BlogPost : AuditEntity
    {
        [MaxLength(200)]
        public string Title { get; set; } = null!;

        [MaxLength(100)]
        public string Slug { get; set; } = null!;

        [MaxLength(60)]
        public string? Category { get; set; }

        [MaxLength(400)]
        public string? Excerpt { get; set; }

        /// <summary>Light markup: "## heading", "### sub-heading", "- list", "**bold**", "[link](url)".</summary>
        [MaxLength(60000)]
        public string Content { get; set; } = null!;

        [MaxLength(500)]
        public string? CoverImage { get; set; }

        [MaxLength(200)]
        public string? SeoTitle { get; set; }

        [MaxLength(300)]
        public string? SeoDescription { get; set; }

        [MaxLength(100)]
        public string? FocusKeyword { get; set; }

        public bool NoIndex { get; set; }

        public bool Published { get; set; }

        public DateTime? PublishAtUtc { get; set; }
    }

    /// <summary>A cover picture uploaded for the blog. Kept in the database so it survives redeploys.</summary>
    public class BlogImage : AuditEntity
    {
        [MaxLength(40)]
        public string ContentType { get; set; } = null!;

        public byte[] Data { get; set; } = null!;
    }
}
