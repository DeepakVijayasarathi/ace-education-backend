# Marketing and lead automation

Website enquiries, Meta lead ads and WhatsApp messages become scored leads under
Admin > Marketing. Every integration below is optional; set it with user-secrets in
development or environment variables in production (`Meta__AppSecret` and so on).

| Setting | What it does |
| --- | --- |
| `Meta:VerifyToken`, `Meta:AppSecret`, `Meta:PageToken` | Meta Lead Ads webhook at `https://<api host>/api/meta/leads` |
| `GoogleSheet:WebhookUrl`, `GoogleSheet:Secret` | Copies leads to a sheet, see `google-sheet-sync.gs` |
| `Leads:NotifyEmail` | Email alert for a new lead (needs the SMTP integration enabled) |
| `Leads:WebhookUrl` | Alert to Slack, Make, Zapier or similar |

Scoring rules live in `LeadScorer.cs`.
