using System.ComponentModel.DataAnnotations;

namespace iucs.ace.application.Dto.Sessions
{
    public class SaveClassLinkRequest
    {
        /// <summary>The meeting link (Zoom, Google Meet, ...). Blank removes it.</summary>
        [MaxLength(1000)]
        public string? Link { get; set; }

        /// <summary>Also use it for the batch's other classes in the 30 days from this class.</summary>
        public bool RepeatForBatch { get; set; }
    }

    public class ClassLinkSavedDto
    {
        public string? Link { get; set; }

        /// <summary>How many classes were given the link.</summary>
        public int ClassCount { get; set; }

        /// <summary>
        /// For a new link on a demo: true when it was sent to the parent on WhatsApp, false when staff
        /// must send it themselves. Null when there is no parent to tell.
        /// </summary>
        public bool? SentToParent { get; set; }
    }

    /// <summary>Where to send someone joining a class. Url null means the built-in classroom.</summary>
    public class ClassLinkJoinDto
    {
        public Guid SessionId { get; set; }
        public string? Url { get; set; }

        /// <summary>The class's own teacher, who ends the class from the portal.</summary>
        public bool IsHost { get; set; }
    }
}
