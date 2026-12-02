# Uni claims — motor self-survey (.NET 10)

Customer takes live, GPS-stamped photos of their car from a single-use link → AI checks for damage →
customer reviews and signs → report + photos are filed in the ERP (Excel now, Odoo later) and UW is notified.

## Run it on your laptop (5 minutes)

1. Install the **.NET 10 SDK** (https://dotnet.microsoft.com/download) and Visual Studio 2022/2026 or VS Code.
2. Open `MotorSurvey.sln` and run the **MotorSurvey.Web** project. Or from a terminal:
   ```
   cd src/MotorSurvey.Web
   dotnet run
   ```
3. Open **http://localhost:5080**: the staff console (no key needed in Development).
4. Pick a policy (from `data/erp_customers.xlsx`) → **Register claim and generate link** → **Open link**.

> `MotorSurvey.Ai.Onnx` needs NuGet packages; Visual Studio restores them automatically.
> If you only want the app without AI, build just `src/MotorSurvey.Web`.

## Test on a real phone (Android / iPhone)

Phones only allow the **live camera and GPS on https**. Easiest options:
- **Visual Studio Dev Tunnels**: in the run button menu → Dev Tunnels → create a public tunnel, run, and open the tunnel URL.
- **ngrok**: `ngrok http 5080`, then open the `https://…ngrok…` address.

Set `Survey:PublicBaseUrl` to that https address so generated links point to it, then send yourself a link.
On plain http (e.g. `http://192.168.x.x:5080`) the camera falls back to the photo picker, which is allowed only while `AllowFileFallback = true`.

## The ERP (Excel now)

`data/erp_customers.xlsx`, sheet **Policies**: 10 sample customers. Edit or add rows; the app re-reads the file on every request.
Signed surveys are "uploaded" to `data/erp_outbox/<ClaimNo>/` (report, photos, signature, payload.json),
and a row is added to `data/erp_outbox/surveys.csv` (opens in Excel).

## Connect Odoo (ERP connection tab)

Everything is done on screen. Open the staff console and go to **ERP connection**.

1. In Odoo (Studio or a small module), make sure you have a model for motor policies, e.g. `x_motor_policy`, with fields for policy no., customer, mobile, email, make, model, year, colour, plate, VIN, cover, dates, sum insured and UW handler.
2. Create an integration user in Odoo and an **API key** for it (Preferences → Account Security → New API Key).
3. In the app, click the **Odoo** card. It highlights and the settings form opens.
4. Enter the Odoo address, database, API version (Odoo 19+ = JSON-2; Odoo 17/18 = JSON-RPC, which also needs the username), the API key and the policy model.
5. Click **Load fields from Odoo**. The app reads the model's fields and fills in the mapping where the names match. Check each box.
6. Click **Test connection**. You should see "Connected" and your first policies.
7. Click **Save and use Odoo**. The app switches straight away, with no restart. New claims read policies from Odoo, and signed surveys are attached to the policy record with a chatter note.

You can switch back to the Excel card the same way, or upload a new Excel file there.
The API key is stored encrypted in `data/erp_settings.json` (keys in `data/keys/`), and is never shown again on screen. Back up the `data` folder, including `keys`.
Microsoft Dynamics 365 and SAP Business One appear as "Coming soon": add them by writing another `IErpClient` and a card.

## Sending the link by Gmail and SMS

The Claims desk sends each link by **SMS + Email** (default), SMS, Email or WhatsApp, and shows whether it was sent.
Customers open the link on their own phone; the photos, signature and report come back to **UW records** and the ERP outbox.
Put the **customer's real mobile and email** in the Excel file (the sample rows use fake numbers).
Without these settings nothing is sent, and the screen tells you to copy the message yourself.

**Gmail (email)**
1. On the Gmail account you send from, turn on **2-Step Verification** (myaccount.google.com → Security).
2. Create an **App password** (myaccount.google.com/apppasswords), a 16-letter code.
3. In `src/MotorSurvey.Web`:
   ```
   dotnet user-secrets set "Messaging:Email:User" "yourname@gmail.com"
   dotnet user-secrets set "Messaging:Email:Password" "the16letterapppassword"
   ```
Gmail limits a personal account to a few hundred emails a day, which is fine for a demo. Use a company mailbox (Microsoft 365 / Google Workspace SMTP) for the pilot.

**SMS and WhatsApp (Twilio)**
1. Sign up at twilio.com (trial credit is free) and get a phone number. Note the **Account SID** and **Auth Token**.
2. On a trial account, verify each phone number you will send to (Console → Verified Caller IDs). Trial messages start with "Sent from your Twilio trial account".
3. Check that SMS to Kuwait (+965) is enabled under Messaging → Settings → Geo permissions.
4. Set:
   ```
   dotnet user-secrets set "Messaging:Twilio:AccountSid" "AC..."
   dotnet user-secrets set "Messaging:Twilio:AuthToken" "..."
   dotnet user-secrets set "Messaging:Twilio:SmsFrom" "+1XXXXXXXXXX"
   ```
   WhatsApp: join the Twilio WhatsApp sandbox from your phone, then set `Messaging:Twilio:WhatsAppFrom` to the sandbox number.
For the pilot, a Kuwaiti SMS provider usually gives better delivery and a sender name like "ILAF"; only `TwilioAsync` in `Services/Messaging.cs` needs changing.

On the server (docker-compose), put the same values in `deploy/.env`: `GMAIL_USER`, `GMAIL_APP_PASSWORD`, `TWILIO_SID`, `TWILIO_TOKEN`, `TWILIO_SMS_FROM`, `TWILIO_WHATSAPP_FROM`.

## Required photos and GPS

12 photos are required: the 8 around the car (numbered on the car diagram), **9. Top view** (phone held up high),
**10. Number plate / VIN**, **11. Odometer** and **12. one damage close-up** (or the best side if there is no damage).
Close-ups 2 and 3 are optional.

**GPS is mandatory** (`Survey:RequireGps`, default true): the survey can't start without location, the camera won't open
without a fresh location (under 2 minutes old), and the server refuses any photo without GPS. If location is off, the customer
sees step-by-step help for Android, iPhone and links opened inside WhatsApp, plus a "Copy link" button to open it in Chrome/Safari.

## Photo checks on the phone

Every photo (live camera or gallery) is checked on the customer's phone before it is accepted:
- **Is there a car?** For the 8 required positions, a small free model (TensorFlow.js COCO-SSD, Apache 2.0) must see a car
  filling a reasonable part of the frame. Photos of screens, rooms or people are refused with a "retake" message.
- **Quality:** blur, too dark, too bright, low resolution.
- First failure: the customer must **retake**. From the second attempt they may "Use anyway (will be reviewed)",
  and the photo is flagged in the report's evidence checks for UW.
- Gallery uploads are **off** (live camera only, BR-02). `Survey:AllowGallery: true` would allow them, flagged as "not taken live".
- Customers can tap a number on the car diagram or the Take button; both offer **Take photo** or **Upload from gallery**.

The model (~5 MB) is downloaded into the server image at build time and cached by the phone. If it can't load, the check is skipped
(never blocks the customer) and UW still sees every photo. It can't tell a real car from a photo of a car on a screen;
the damage model you train later is the place for stronger fraud checks.

## AI damage check with Google Gemini (free tier)

1. Get a free key: **aistudio.google.com → Get API key → Create API key** (no card needed).
2. Server (AWS terminal): `printf "GEMINI_API_KEY=your-key\n" >> deploy/.env` then `sudo docker compose -f deploy/docker-compose.yml up -d --build`.
   Laptop: `dotnet user-secrets set "Ai:Gemini:ApiKey" "your-key"` in `src/MotorSurvey.Web`.
3. The staff console header shows **AI: Gemini (gemini-3.5-flash)**.

Two kinds of Google key work, and the app picks the right address automatically:
- **AI Studio key** (starts with `AIza`) → Gemini API (`generativelanguage.googleapis.com`).
- **Vertex AI express mode key** (starts with `AQ.`) → Vertex AI (`aiplatform.googleapis.com`); the header shows "…, Vertex AI".
Set `GEMINI_MODEL=` in `deploy/.env` to a model your key can use (e.g. `gemini-3.5-flash-lite`).

All photos of a survey go to Gemini in **one request**. It returns each damage (type, part, severity, confidence),
reads plate / VIN / odometer, and flags suspicious photos (screens, no vehicle, wrong position, a different car).
Findings under `Survey:ReviewConfidence` and every flagged photo go to UW review. If Gemini fails (limit reached, wrong key),
the survey still completes and goes to manual review with the reason shown.

**AI review for UW** (same Gemini request, no extra cost): each survey also gets a recommendation —
**Approve** (genuine, consistent, clear damage) · **Inspect** (needs a closer look or a physical survey) · **Refer** (possible fraud:
different car or colour/plate vs the policy, screen photos, the same damage shown twice, old rust) — with a short summary and reasons.
Gemini is given the policy's make, model, colour and plate to compare. It appears in UW records (badge in the list), the report and the ERP payload,
never on the customer's screen. Anything other than Approve is flagged for review. It is a suggestion; the underwriter decides.

**Important:** on Google's **free tier, the photos may be used to improve Google's products and reviewed by people.**
Use it for demos with test cars. For real customers, enable billing on the key (paid tier: data not used for training,
a few cents per survey) or switch to your own trained model (below). Free-tier models change over time: if Google
retires `gemini-3.5-flash`, set `GEMINI_MODEL=` in `deploy/.env` to a current one from ai.google.dev/gemini-api/docs/pricing.

## The AI model (your own, later)

Until a model is installed, every survey is routed to manual UW review (and says so).
1. Train RF-DETR on your claim photos: see `training/README.md`.
2. Copy the exported file to `src/MotorSurvey.Web/models/damage.onnx` (optional: `models/parts.onnx`).
3. Build with the AI engine: `dotnet run -p:UseOnnx=true` (or `--build-arg USE_ONNX=true` for Docker).
4. Set `Ai:ClassNames` and `Ai:InputSize` to match your training.

## Settings (`appsettings.json`)

| Setting | Meaning |
|---|---|
| `Survey:PublicBaseUrl` | https address customers open (used in the links) |
| `Survey:LinkValidHours` | link expiry, default 48 (BR-01) |
| `Survey:ReviewConfidence` | findings below this go to UW review, default 0.70 (BR-12) |
| `Survey:AllowFileFallback` | allow the photo picker when the live camera is unavailable. **false in production** (BR-02) |
| `Survey:StaffKey` | first password of the UBG admin (`ubgadmin`) if `Ubg:AdminPassword` is empty; changed at first sign-in |
| `Ubg:AdminPassword` / `Ubg:AdminEmail` | optional first password and email for the UBG admin account |
| `Erp:Provider` | `Excel` or `Odoo` |

## Deploy the pilot (one server)

`deploy/docker-compose.yml` runs the app behind Caddy with automatic HTTPS. Set `SURVEY_DOMAIN`, `STAFF_KEY` (and Odoo values) in a `.env` file next to it, then:
`docker compose -f deploy/docker-compose.yml up -d --build`

## Companies, users and licenses (UBG admin)

One server serves several client companies; each company only sees its own claims, users and ERP connection.

- **UBG admin portal:** `https://<your-domain>/admin`. Sign in as `ubgadmin` (first password = `STAFF_KEY`, or `UBG_ADMIN_PASSWORD`); you must choose a new password at first sign-in.
- **Companies:** add, edit, upload logo, delete. Each new company gets an 8-character license key (letters and numbers) valid for one year.
- **License:** change the expiry date or create a new key (+1 year). From 3 days before expiry, users see a reminder at sign-in. After expiry, sign-in and the customer survey links stop until renewed; claims and photos are kept.
- **Users:** up to 100 per company, each with full name, username and email ID; role Staff or Company admin (Company admin also manages the ERP connection). A password is generated and emailed; if email is not set up it is shown once to the UBG admin. Users choose their own password at first sign-in. Reset password, disable/enable and delete are on each row.
- **Staff sign-in:** `https://<your-domain>/` with username **or** email ID. A wrong username/email shows "Username or email ID is wrong"; 5 wrong passwords lock the account for 15 minutes.
- **Data:** `data/companies.json`, `data/users.json`, and per company `data/companies/<id>/` (logo, ERP settings, Excel file). Claims from before this version are moved to the company `ilaf` automatically.

## Project layout

```
src/MotorSurvey.Core      models + interfaces (IErpClient, IDamageDetector, IClaimStore, IFileStore, ILinkSender)
src/MotorSurvey.Web       API, client survey page, staff console, Excel + Odoo connectors, report, background AI worker
  wwwroot/survey.html     client survey (English/Arabic, live camera, GPS, signature) — phones and tablets
  wwwroot/index.html      staff console: claims desk + UW records
  data/                   erp_customers.xlsx; claims, photos and outbox are created here at runtime
src/MotorSurvey.Ai.Onnx   RF-DETR ONNX inference (optional, build with -p:UseOnnx=true)
training/                 Python script to train and export the model
deploy/                   Dockerfile + docker-compose with HTTPS
```

## Before go-live (pilot is ready; these are the production steps)

- Optional: single sign-on (Azure AD / Entra ID) for company users.
- Replace `JsonClaimStore` with a PostgreSQL / SQL Server implementation of `IClaimStore` when you run more than one server.
- Replace `LogLinkSender` with your SMS gateway / WhatsApp Business API.
- Set `AllowFileFallback` to false, set a retention period for photos with compliance, and back up `data/`.
- Generate a PDF from `report.html` if UW needs PDF (e.g. Playwright for .NET, Apache 2.0).
