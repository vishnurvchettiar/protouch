# ProTouch Clinic

ASP.NET Core 9 / Blazor Server clinic management portal.

## Included

- Responsive client portal with progress dashboard, appointments, billing alerts and WhatsApp contact.
- Real profile-photo upload and meal-photo upload to `wwwroot/uploads`.
- Daily check-in focused on weight, meal photo and diet/activity notes. Calorie/macro UI has been removed.
- Admin client directory, client inspector, visit check-in/out and billing.
- Limits on public forms, and suspended clients cannot sign in.
- Invite-only client onboarding. Clients open a one-hour invitation link, enter the activation code shown to the admin and choose their own password.
- WhatsApp-first communication center with audience filters and prefilled `wa.me` links for each recipient.
- Fee reminder, diet reminder and appointment reminder templates.
- WhatsApp activity log. Manual mode does not silently send messages; each message is opened in WhatsApp for the clinic operator to review/send.
- MSG91 integration for SMS OTPs and approved-template WhatsApp campaigns.
- `ProTouch.sln` is included.

## Public site design

The public pages (home, services, service detail, booking) use one design system:

- `ClinicApp/wwwroot/ptx.css`: all styles, scoped under a `.px` wrapper so the admin and client dashboards are unaffected.
- `ClinicApp/wwwroot/ptx.js`: GSAP animations and interactions. It falls back to a plain page when GSAP is missing or the visitor prefers reduced motion.
- `ClinicApp/wwwroot/lib/gsap/`: GSAP and ScrollTrigger, served locally (GreenSock standard licence, see the header in each file).
- `ClinicApp/Components/Public/`: shared nav, footer, wave dividers, the service catalogue (`PublicCatalog.cs`) and the interactive pieces (BMI estimator, gallery, feedback, booking forms).
- Pages are server-rendered. Only the forms and widgets are interactive Blazor components, so the animation layer never fights Blazor's DOM updates.

## Where data is saved

Everything the clinic saves is kept in the database: clients, check-ins, meal reviews, diet plans, settings,
bookings, feedback, uploaded meal and profile photos, diet plan documents and the keys that keep people signed in.

- **MongoDB Atlas (production).** Set `MONGODB_URI` in Render. Data stays in Atlas when Render restarts or deploys.
- **PostgreSQL.** `DATABASE_URL` remains supported for services already using PostgreSQL.
- **SQLite (development only).** The local app uses `Data/app.db`; production will not silently fall back to Render's temporary filesystem.

## Demo credentials

Admin:
- Email: `admin@clinic.com`
- Password: `AdminPass123!`

Seed client examples:
- `sarah@gmail.com` / `ClientPass123!`
- `david@gmail.com` / `ClientPass123!`
- `emma@gmail.com` / `ClientPass123!`

Change all demo passwords before production use.

## WhatsApp setup

Set these values in the Admin dashboard's **Settings → MSG91 messaging** section (or as environment configuration):

- `MSG91:AuthKey`
- `MSG91:OtpTemplateId` — an approved SMS template containing `##OTP##`
- `MSG91:WhatsAppIntegratedNumber` — your connected WhatsApp Business number with country code
- `MSG91:WhatsAppTemplateName`
- `MSG91:WhatsAppTemplateLanguage` (usually `en`)
- `WhatsApp:ClinicNumber` — destination for the test message

Choose **MSG91 (live)** and save. Keep the mode on **Test (simulated)** until the MSG91 settings and approved templates are ready.

The OTP endpoint sends SMS through MSG91. The admin WhatsApp center sends approved MSG91 templates in batches of up to 100 recipients; configure the WhatsApp template with a single body variable for the personalized campaign message. WhatsApp template approval and an integrated WhatsApp Business number are required by MSG91 before live delivery.

Sign-in needs only an email and password, so it does not depend on MSG91 or any other messaging provider.

To add a client, create an invitation in the Admin dashboard. The admin sees a 6-digit activation code next to the invitation and passes it to the client. The client opens the invitation link, enters the code and chooses a password. The link and code expire after one hour, and five wrong codes lock the invitation for 15 minutes.

### WhatsApp delivery status

To see Sent, Delivered, Read or Failed for each person, copy the webhook address from **Settings → Delivery status**. In MSG91, open **WhatsApp → Webhook (New) → Create Webhook**, choose **On Outbound Report Received**, paste the address and keep `crqid`, `eventName` and `reason` in the parameters. The address contains a secret, so keep it private. MSG91 pauses the webhook if it gets a 4xx answer; if statuses stop updating, check there first.

### Meta Cloud API for bulk WhatsApp campaigns

Bulk campaigns can use Meta Cloud API separately from MSG91. In the admin **Settings** page, choose **Meta Cloud API** under **Bulk provider**. Configure these secrets in the Render service environment (do not save the access token in MongoDB or source control):

- `WhatsApp__Meta__AccessToken` — a durable Meta system-user access token with `business_management`, `whatsapp_business_management`, and `whatsapp_business_messaging` permissions and access to the clinic's WhatsApp account.
- `WhatsApp__Meta__PhoneNumberId` — the business phone-number ID from Meta's WhatsApp API Setup panel (not the displayed phone number).
- `WhatsApp__Meta__ApiVersion` — optional; defaults to `v27.0`.

For each campaign, enter the exact approved template name and language code. The preview must match the approved template body; `{{Name}}` is sent as a body parameter. Meta template messages are required for proactive bulk messages outside the 24-hour customer-service window. Confirm every recipient opted in before sending. ProTouch caps Meta bulk campaigns at 100 accepted messages per India Standard Time day and records campaign results in `WhatsAppLogs`.

Meta setup: create a Meta app with the WhatsApp use case, connect the clinic business phone number, create and approve the message template, then create a system-user access token and assign the WhatsApp assets. See [Meta Cloud API setup](https://developers.facebook.com/documentation/business-messaging/whatsapp/get-started/) and [WhatsApp pricing](https://developers.facebook.com/documentation/business-messaging/whatsapp/pricing/).

## Run

You need the .NET 11 SDK. From the solution directory:

```cmd
dotnet restore
dotnet build ProTouch.sln
dotnet run --project ClinicApp\ClinicApp.csproj
```

Local development uses SQLite by default. Production requires MongoDB Atlas or a configured PostgreSQL database; it will fail at startup rather than silently saving to Render's temporary filesystem.

## Running in production

- **Health check:** set Render's **Health Check Path** to `/health/ready`. It checks the database and that the Blazor script was published, so Render keeps the previous version running when a new build is broken.
- **Pause a public form:** set `Features__Bookings=false` or `Features__Feedback=false` in Render.
- **Logs:** written as one JSON object per line. Search by `LogLevel` or `Category`.
- **Tracing and p95 response time:** set `OTEL_EXPORTER_OTLP_ENDPOINT` (and `OTEL_EXPORTER_OTLP_HEADERS` for the key) to any OpenTelemetry service. Nothing is sent without it. Webhook requests are never traced, because their address contains a secret.
- **Limits:** 20 sign-in requests and 1,000 other requests a minute per visitor.
- **One instance only:** live page connections, form limits and the check that stops double bookings are kept in memory. Before running more than one instance, add sticky sessions and move the limits to a shared store.
- **Checks:** every pull request runs the tests, a package vulnerability scan and a start-up test of the real Docker image. Dependabot proposes package updates once a month.

## MongoDB Atlas and Render

Create an Atlas database user with read/write access only to the `protouch` database. In Render, add these environment variables to the web service:

| Variable | Value |
| --- | --- |
| `MONGODB_URI` | The Atlas `mongodb+srv://...` connection string (keep it in Render, never in Git) |
| `MongoDb__DatabaseName` | Optional; defaults to `protouch` |
| `BootstrapAdmin__Email` | Optional first admin email, used only when the database has no matching account |
| `BootstrapAdmin__Password` | Optional first admin password; choose a strong secret and store it only in Render |

Allow the Render service to connect in Atlas **Network Access**. If you use a broad `0.0.0.0/0` entry because Render's outbound IP can change, keep a strong database-user password and the database user's role limited to this database. Atlas warns when a `/0` address is allowed.

The app stores clinic records, uploaded photos, diet-plan documents, and Identity accounts in MongoDB collections. Private upload routes check that the requester owns the file or is an admin.

### Import existing SQLite data once

If you have a SQLite backup with records you want to keep, configure `MONGODB_URI` locally using .NET user-secrets or your shell, then run the import from the app's project directory:

```powershell
dotnet run --project ClinicApp\ClinicApp.csproj -- --migrate-sqlite "C:\path\to\app.db"
```

The importer makes a temporary copy of SQLite, applies pending SQLite migrations to that copy, and merges Identity, clinic, booking, feedback, settings, and uploaded file records into Atlas while preserving IDs. The source database is not modified. Existing Atlas documents are not overwritten; records already present by primary or unique key are skipped, and source user-role links are mapped to the roles already in Atlas. The operation can be safely retried after an interrupted import. The SQLite source file must be available on the machine running the import, and `MONGODB_URI` must be configured locally without committing or sharing it. Render's free service does not provide shell access or persistent disks, so make a verified SQLite backup before switching a live service to MongoDB.

The included SQLite file may contain demo accounts with publicly documented default passwords. Import those accounts only for testing, then immediately change their passwords before using the site for real clients.

After deploying, verify that MongoDB Atlas shows the expected collections and that a test record still exists after a Render redeploy. The Atlas free cluster has a 0.5 GB storage cap; backups for free clusters are a separate optional feature and may not be available to every project. Since these records are important clinic and client data, keep a separate backup or use an Atlas tier with managed backups before relying on it for production. [Atlas free-cluster limits](https://www.mongodb.com/docs/atlas/reference/free-shared-limitations/) · [Atlas backup options](https://www.mongodb.com/docs/atlas/backup-restore-cluster/)
