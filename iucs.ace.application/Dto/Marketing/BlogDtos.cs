using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.Marketing
{
    public class SaveBlogPostRequest
    {
        [Required, MaxLength(200)] public string Title { get; set; } = null!;
        /// <summary>Left empty, it is made from the title.</summary>
        [MaxLength(100)] public string? Slug { get; set; }
        [MaxLength(60)] public string? Category { get; set; }
        [MaxLength(400)] public string? Excerpt { get; set; }
        [Required, MaxLength(60000)] public string Content { get; set; } = null!;
        [MaxLength(500)] public string? CoverImage { get; set; }
        [MaxLength(200)] public string? SeoTitle { get; set; }
        [MaxLength(300)] public string? SeoDescription { get; set; }
        [MaxLength(100)] public string? FocusKeyword { get; set; }
        public bool NoIndex { get; set; }
        public bool Published { get; set; }
        public DateTime? PublishAtUtc { get; set; }
    }

    public class BlogPostDto
    {
        public Guid Id { get; set; }
        public string Title { get; set; } = null!;
        public string Slug { get; set; } = null!;
        public string? Category { get; set; }
        public string? Excerpt { get; set; }
        public string Content { get; set; } = null!;
        public string? CoverImage { get; set; }
        public string? SeoTitle { get; set; }
        public string? SeoDescription { get; set; }
        public string? FocusKeyword { get; set; }
        public bool NoIndex { get; set; }
        public bool Published { get; set; }
        public DateTime? PublishAtUtc { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime? UpdatedAtUtc { get; set; }
    }
}
