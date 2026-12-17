# Decimal product updates (contract, version 1)

The contract between ProductHub and the products (VisionPilot Setup, Station, Hub, and Lookit) for updates. It builds on `SPEC.md`
(the same encoding, keys and licences). F-2739.

Owner decisions (2026-12-02):

- Updates come from ProductHub, for every Decimal product (Lookit too).
- Ask, then install: the product downloads and checks a new version in the background and installs it only when a user presses Update.
  The Station offers it only to an administrator and never while a line runs. The Hub installs its own update at a time an administrator picks.
- Lines without internet: the Hub gets the Stations' updates (from ProductHub, or an administrator loads an offline package) and the
  Stations get them from their Hub.
- Only a licensed copy (or Setup in its free trial) is answered.

## 1. Parts

| Part | Where | Does |
|---|---|---|
| `UpdateText`, `UpdateManifest`, `UpdatePackage` | `DecimalCorp.Licensing` (`Update.cs`) | Reads and checks a signed update and an offline package. |
| `UpdateManager`, `HttpUpdateServer` | `DecimalCorp.Licensing` (`UpdateClient.cs`) | Asks for an update, downloads, checks, keeps it ready, starts the installer when asked. |
| `UpdateIssuer` | `DecimalCorp.Licensing.Issuing` | Signs an update (ProductHub; `tools/DevLicence package` for tests). |

## 2. Encoding

As SPEC.md section 2: base64url without padding, ECDSA P-256 with SHA-256, 64-byte `r || s` signatures, the same keys (`kid`).
The signed text uses its own prefix, so a licence can never be read as an update or the other way round.

## 3. Signed update

`DUPD1.` + b64u(json) + `.` + b64u(signature over the ASCII text `DUPD1.` + b64u(json)).

```json
{
  "v": 1,
  "kid": "ph-2026-1",
  "product": "VisionPilot.Station",
  "version": "1.4.0",
  "file": "VisionPilot-Station-Setup-1.4.0.exe",
  "size": 48213504,
  "sha256": "lower-case hex of the installer",
  "notes": "What changed, in plain words for the user.",
  "issued": "2026-12-02T10:00:00Z"
}
```

| Field | Rule |
|---|---|
| `product` | The exact product name (`VisionPilot.Setup`, `VisionPilot.Station`, `VisionPilot.Hub`, `Lookit`, …). |
| `version` | `major.minor[.build[.revision]]`; text after `+`, `-` or a space is ignored. |
| `file` | A plain file name ending in `.exe` or `.msi`: no folder, no `..`, no `:`. |
| `size`, `sha256` | Of the installer. The product checks both after the download and again just before it starts the installer. |

The download address is **not** signed (a Hub serves the same file from another address); the hash in the signed text protects it.

What the product checks, in this order: the text reads; `kid` is trusted and the signature is right; `product` is its own; `version` is
newer than the running version (never the same, never older); after the download, `size` and `sha256` match.

## 4. ProductHub online API

`POST /api/updates/v1/check`

```json
{ "product": "VisionPilot.Setup", "version": "1.1.0", "licence": "DLIC1....", "request": null }
```

- `licence`: the product's licence text when it has a valid one. A copy in its free trial (Setup) sends `licence: null` and its
  request code in `request` (`DREQ1.`), so ProductHub can count trials per PC. A product without signed licences (Lookit; owner decision
  2026-12-02: "Updates without a licence" is on for it in ProductHub) always sends its request code: `UpdateOptions.RequestCode = UpdateOptions.ForThisPc("Lookit", version)`.
- `200 { "update": "DUPD1....", "url": "https://.../file.exe" }` when a newer version is released for this licence;
  `200 { "update": null }` when the product is up to date. `url` may be absolute or relative to the server that answered.
- Errors as SPEC.md section 6 (`4xx { "error", "message" }`):

| Code | When |
|---|---|
| `not_licensed` (403) | No licence and no trial request, or the licence is not genuine, expired or for another PC. |
| `blocked` (403) | The licence is blocked. |
| `wrong_product` (422) | The licence is for another product. |
| `bad_request` (400) | The body cannot be read. |

ProductHub decides which version a licence gets: normally the newest released version; it can hold a customer on a version (for example
until their validation is done) or offer a version to some customers first. It may log the check (licence id, PC, version) to show
who runs which version.

`GET <url>` returns the installer. ProductHub may protect it (for example a short-lived link); the product just downloads it.

## 5. A Hub as the plant's update server

A Station asks its Hub, never the internet. The Hub offers the same call, `POST /api/updates/v1/check`, and:

1. checks the Station's licence itself (`LicenceVerifier.CheckElsewhere`: signature, product, expiry, renewal deadline; the Hub cannot
   check the Station's PC). No valid licence: `403 not_licensed`.
2. when it can reach ProductHub, passes the call on, downloads the installer once, checks it and keeps it; the answer's `url` then points
   at the Hub: `api/updates/v1/files/<sha256>`.
3. when it cannot, answers with the newest update it holds for that product (downloaded earlier, or loaded from an offline package).

`GET /api/updates/v1/files/<sha256>` serves a kept installer. A Hub is not trusted: the Station checks the signature and the hash.
A Hub on the plant network may use plain HTTP for this; the signature and hash still protect the update.

## 6. Offline package

A `.vpupd` file is a zip with two entries: `update.dupd` (the signed text) and the installer under its `file` name. ProductHub's admin page
offers it for download; an administrator loads it into the Hub (web page Updates) or into Setup. It is used only when it is genuine, for that
product and newer.

## 7. Installing

The product keeps the checked installer in `%ProgramData%\VisionPilot\Updates\<Setup|Station|Hub>` and starts it only when a user (the
Hub: an administrator, at the time picked) asks. The installers are Inno Setup: `/SILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS`;
they close the running app, keep all data and start Setup or the Station again afterwards. Windows asks for administrator rights.
