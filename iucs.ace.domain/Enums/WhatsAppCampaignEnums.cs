namespace iucs.ace.domain.Enums
{
    /// <summary>Once is a single send; the others keep running and message people as events happen.</summary>
    public enum WhatsAppCampaignTrigger
    {
        Once,
        NewLead,
        FeeDue,
        ClassReminder,
        /// <summary>Hours before a booked demo.</summary>
        DemoReminder,
    }

    public enum WhatsAppAudience
    {
        ActiveParents,
        Batch,
        Leads,
    }

    /// <summary>Scheduled to Cancelled belong to a single send, Active and Paused to an automation.</summary>
    public enum WhatsAppCampaignStatus
    {
        Scheduled,
        Sending,
        Completed,
        Cancelled,
        Active,
        Paused,
    }

    /// <summary>The question a parent is on after tapping Yes on a campaign.</summary>
    public enum WhatsAppInterestStep
    {
        Name,
        Age,
        Course,
        CallTime,
        Done,
        // Added later, so the stored numbers above never shift.
        ChildName,
        DemoDay,
        DemoTime,
        // The lead_intro_details template's own five questions, asked one at a time.
        IntroName,
        IntroChildName,
        IntroAge,
        IntroDemo,
        IntroCallback,
    }

    /// <summary>In delivery order, so a late "sent" receipt never overwrites "read".</summary>
    public enum WhatsAppMessageStatus
    {
        Pending,
        Sending,
        Sent,
        Delivered,
        Read,
        Failed,
        Skipped,
    }
}
