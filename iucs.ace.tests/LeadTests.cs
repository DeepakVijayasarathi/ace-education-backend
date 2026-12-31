using System.Text.Json;
using iucs.ace.api.Controllers;
using iucs.ace.api.Data;
using iucs.ace.application.Common.Exceptions;
using iucs.ace.application.Dto.Marketing;
using iucs.ace.application.Services;
using iucs.ace.domain.Entities.Marketing;
using iucs.ace.domain.Enums;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace iucs.ace.tests
{
    public class LeadTests : IDisposable
    {
        private readonly TestDatabase _db = new();
        private readonly LeadService _service;

        public LeadTests() => _service = new LeadService(_db.UnitOfWork);

        public void Dispose() => _db.Dispose();

        [Fact]
        public void A_complete_interested_enquiry_is_hot_and_due_today()
        {
            var result = LeadScorer.Score(new Lead
            {
                Name = "Asha", Phone = "+91 98765 43210", Email = "a@example.com",
                ChildAge = "6 years", WantsCall = true, Message = "Phonics demo please",
            });

            Assert.Equal(90, result.Score);
            Assert.Equal("hot", result.Tier);
            var today = new DateOnly(2026, 12, 24);
            Assert.Equal(today, LeadScorer.FollowUpFor(result.Score, today));
        }

        [Fact]
        public void A_child_outside_the_age_range_lowers_the_score_but_never_below_zero()
        {
            var result = LeadScorer.Score(new Lead { Name = "X", ChildAge = "20", WillInvest = "no" });

            Assert.Equal(0, result.Score);
            Assert.Equal("cold", result.Tier);
        }

        [Fact]
        public async Task The_same_whatsapp_number_cannot_be_added_twice()
        {
            await _service.AddManualAsync(new ManualLeadRequest { Name = "Asha", Phone = "+91 98765 43210" });

            var error = await Assert.ThrowsAsync<ConflictException>(() =>
                _service.AddManualAsync(new ManualLeadRequest { Name = "Other", Phone = "098765-43210" }));

            Assert.Contains("Asha", error.Message);
        }

        [Fact]
        public async Task Many_leads_join_and_leave_a_group_and_keep_their_other_groups()
        {
            var a = await _service.AddManualAsync(new ManualLeadRequest { Name = "A", Phone = "9876543210", Groups = ["Grammar Level 1"] });
            var b = await _service.AddManualAsync(new ManualLeadRequest { Name = "B", Phone = "9876543211", Groups = ["Grammar"] });
            var full = await _service.AddManualAsync(new ManualLeadRequest
            {
                Name = "Full", Phone = "9876543212", Groups = Enumerable.Range(0, 5).Select(i => new string((char)('a' + i), 97)).ToList(),
            });
            var other = await _service.AddManualAsync(new ManualLeadRequest { Name = "Other", Phone = "9876543213" });
            List<Guid> ids = [a.Id, b.Id, full.Id];

            Assert.Equal(new AssignLeadGroupResult(1, 1), await _service.AssignGroupAsync(new() { LeadIds = ids, Group = " Grammar " }));
            Assert.Equal(new[] { "Grammar Level 1", "Grammar" }, (await _service.GetAsync(a.Id)).Groups);
            Assert.Equal(new[] { "Grammar" }, (await _service.GetAsync(b.Id)).Groups);
            Assert.Empty((await _service.GetAsync(other.Id)).Groups);

            Assert.Equal(new AssignLeadGroupResult(2, 0), await _service.AssignGroupAsync(new() { LeadIds = ids, Group = "grammar", Remove = true }));
            Assert.Equal(new[] { "Grammar Level 1" }, (await _service.GetAsync(a.Id)).Groups);
            Assert.Empty((await _service.GetAsync(b.Id)).Groups);

            await Assert.ThrowsAsync<DomainValidationException>(() => _service.AssignGroupAsync(new() { LeadIds = ids, Group = "a;b" }));
        }

        [Fact]
        public async Task Deleting_many_leads_hides_only_those_and_keeps_their_records()
        {
            var a = await _service.AddManualAsync(new ManualLeadRequest { Name = "A", Phone = "9876543210" });
            var b = await _service.AddManualAsync(new ManualLeadRequest { Name = "B", Phone = "9876543211" });
            var kept = await _service.AddManualAsync(new ManualLeadRequest { Name = "Kept", Phone = "9876543212" });

            Assert.Equal(2, await _service.DeleteManyAsync([a.Id, b.Id, Guid.NewGuid()]));
            Assert.Equal(kept.Id, Assert.Single(await _service.ListAsync()).Id);
            Assert.Equal(3, await _db.Context.Set<Lead>().IgnoreQueryFilters().CountAsync());
        }

        [Fact]
        public async Task Closing_a_lead_clears_its_follow_up_date()
        {
            var lead = await _service.AddManualAsync(new ManualLeadRequest { Name = "Asha", Phone = "9876543210" });
            Assert.NotNull(lead.FollowUpOn);

            var updated = await _service.UpdateAsync(lead.Id, new UpdateLeadRequest
            {
                Status = LeadStatus.Enrolled, FollowUpOn = lead.FollowUpOn, Notes = " joined ",
            });

            Assert.Null(updated.FollowUpOn);
            Assert.Equal("joined", updated.Notes);
        }

        [Fact]
        public void A_meta_form_answer_set_becomes_a_lead()
        {
            using var data = JsonDocument.Parse("""
                {"campaign_name":"Phonics","field_data":[
                  {"name":"full_name","values":["Ravi Iyer"]},
                  {"name":"phone_number","values":["+919876543210"]},
                  {"name":"child_age","values":["7"]},
                  {"name":"want_a_call","values":["yes"]}]}
                """);

            var lead = MetaLeadsController.ToLead(data.RootElement, "123");

            Assert.Equal("Ravi Iyer", lead.Name);
            Assert.Equal("7", lead.ChildAge);
            Assert.True(lead.WantsCall);
            Assert.Equal("meta", lead.Source);
            Assert.Equal("123", lead.ExternalId);
            Assert.DoesNotContain("Ravi", lead.Message);
        }

        [Theory]
        [InlineData("google.com", null, "search")]
        [InlineData("l.instagram.com", null, "social")]
        [InlineData("", "cpc", "google_ads")]
        [InlineData("aceeducations.com", null, "direct")]
        [InlineData("someblog.net", null, "referral")]
        public void The_source_is_read_from_medium_then_referrer(string host, string? medium, string expected) =>
            Assert.Equal(expected, PublicLeadsController.Classify(host, medium, "aceeducations.com"));

        [Fact]
        public async Task A_blog_post_is_public_only_once_published_and_due()
        {
            var blog = new BlogService(_db.UnitOfWork);
            var draft = await blog.CreateAsync(new SaveBlogPostRequest { Title = "Phonics: 5 Tips!", Content = "Body" });
            await blog.CreateAsync(new SaveBlogPostRequest { Title = "Later", Content = "Body", Published = true, PublishAtUtc = DateTime.UtcNow.AddDays(2) });

            Assert.Equal("phonics-5-tips", draft.Slug);
            Assert.Empty(await blog.ListAsync(publishedOnly: true));
            await Assert.ThrowsAsync<NotFoundException>(() => blog.GetPublishedAsync(draft.Slug));
            await Assert.ThrowsAsync<ConflictException>(() =>
                blog.CreateAsync(new SaveBlogPostRequest { Title = "Phonics 5 tips", Content = "Body" }));

            await blog.UpdateAsync(draft.Id, new SaveBlogPostRequest { Title = draft.Title, Content = "Body", Published = true });

            Assert.Equal("phonics-5-tips", Assert.Single(await blog.ListAsync(publishedOnly: true)).Slug);
        }

        [Fact]
        public void An_upload_is_a_picture_only_if_its_bytes_say_so()
        {
            Assert.Equal("image/png", BlogController.ImageType([0x89, 0x50, 0x4E, 0x47, 0x0D]));
            Assert.Null(BlogController.ImageType("<svg onload=alert(1)>"u8.ToArray()));
        }

        [Fact]
        public async Task The_marketing_menu_is_added_once()
        {
            await DatabaseInitializer.EnsureMarketingMenusAsync(_db.Context);
            await _db.Context.SaveChangesAsync();
            await DatabaseInitializer.EnsureMarketingMenusAsync(_db.Context);
            await _db.Context.SaveChangesAsync();

            Assert.Equal(13, await _db.Context.MenuItems.CountAsync(m => m.Section == "Marketing"));

            // Pages added later go right after the page they belong with.
            for (var i = 0; i < 2; i++)
            {
                await DatabaseInitializer.EnsureExtraFeatureMenusAsync(_db.Context);
                await _db.Context.SaveChangesAsync();
            }
            var paths = await _db.Context.MenuItems.Where(m => m.Section == "Marketing").OrderBy(m => m.SortOrder).Select(m => m.Path).ToListAsync();
            Assert.Equal("/admin/marketing/groups", paths[paths.IndexOf("/admin/marketing/enquiries") + 1]);
            foreach (var path in new[] { "/admin/marketing/groups", "/admin/whatsapp-log", "/admin/whatsapp-templates" })
                Assert.Equal(1, await _db.Context.MenuItems.CountAsync(m => m.Path == path));
        }
    }
}
