using System.Reflection;
using iucs.ace.api.Controllers;
using Microsoft.AspNetCore.Authorization;
using Xunit;

namespace iucs.ace.tests
{
    public class PublicCourseListTests
    {
        /// <summary>The public enrollment form requires a course, so families must be able to load the list signed out.</summary>
        [Fact]
        public void CourseOptions_AreOpenToSignedOutFamilies()
        {
            var action = typeof(CoursesController).GetMethod(nameof(CoursesController.ListOptions))!;
            Assert.NotNull(action.GetCustomAttribute<AllowAnonymousAttribute>());
        }
    }
}
