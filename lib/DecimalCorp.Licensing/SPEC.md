# Decimal licence format, version 1

This is the contract between the products (VisionPilot Setup, Station and Hub, and later products) and
ProductHub, which issues licences. The products use the `DecimalCorp.Licensing` library to check licences.
ProductHub signs them. Both sides follow this file. A change to it needs a new version (`DLIC2`, `DREQ2`).

## 1. Parts

| Part | Who makes it | What it is |
|---|---|---|
| Activation key | ProductHub | `XXXXX-XXXXX-XXXXX-XXXXX-XXXXX`: 25 random characters from `0123456789ABCDEFGHJKLMNPQRSTUVWXYZ` (no I, O). It decodes to nothing. ProductHub stores it with the customer, product, edition, features, expiry and activation limit. |
| Request code | The product | Says which product and which PC asks. Text starting `DREQ1.`, or a `.req` file holding that text. Not signed, not secret. |
| Licence | ProductHub | Text starting `DLIC1.`, or a `.lic` file holding that text. Signed with ProductHub's private key. The product trusts only this. |

## 2. Encoding

- `b64u` means base64url without padding (RFC 4648 section 5).
- JSON is UTF-8, property names exactly as written below. Unknown properties are ignored.
- Times are UTC in ISO 8601 with a `Z` (`2026-12-02T10:15:00Z`).

## 3. Machine fingerprint

Three ids of the PC. Each is hashed and only the hash leaves the PC.

| Key | Windows source | Linux source |
|---|---|---|
| `m` | `HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuid` | `/etc/machine-id` |
| `b` | WMI `Win32_BaseBoard.SerialNumber` | `/sys/class/dmi/id/board_serial` |
| `d` | WMI `Win32_DiskDrive.SerialNumber` of the disk that holds Windows (index 0 when unknown) | (none) |

- Value: trimmed and upper-cased. Empty, `0`, `NONE`, `DEFAULT STRING`, `TO BE FILLED BY O.E.M.`, `NOT APPLICABLE`, `SYSTEM SERIAL NUMBER` and values made of one repeated character count as missing.
- Hash: `b64u( SHA-256( "Decimal.Licensing.v1|" + key + "|" + value ) )`, first 16 bytes only (22 characters).
- **Match rule:** take the ids the licence holds. `needed = min(2, count)`. The PC matches when at least `needed` of them are equal to the PC's ids, and `needed >= 1`. A new disk or a new board alone keeps the licence; a different PC fails.

## 4. Request code

`DREQ1.` + `b64u(json)`:

```json
{ "v": 1, "product": "VisionPilot.Station", "version": "1.4.0", "machine": "LINE3-PC",
  "fp": { "m": "...", "b": "...", "d": "..." }, "created": "2026-12-02T10:15:00Z", "nonce": "b64u 12 bytes" }
```

`machine` is the PC name, shown to licensing staff so they know which PC it is. ProductHub must check that
`product` equals the key's product.

## 5. Licence

`DLIC1.` + `b64u(payload json)` + `.` + `b64u(signature)`.

- The signature is ECDSA P-256 with SHA-256 over the ASCII bytes of `DLIC1.` + `b64u(payload json)` (everything
  before the second dot). It is the 64-byte `r || s` form (IEEE P1363), not DER.
- A `.lic` file may hold lines starting with `#` before the licence (customer, product, expiry for people to read).
  The product ignores them and all white space, so a licence pasted across several lines works.

Payload:

```json
{
  "v": 1,
  "kid": "ph-2026-1",
  "lid": "2b7c4e0a-1f6e-4d7a-9a51-0d6c5b9f1e22",
  "product": "VisionPilot.Station",
  "edition": "Standard",
  "customer": "Acme Pharma Ltd",
  "fp": { "m": "...", "b": "...", "d": "..." },
  "issued": "2026-12-02T10:15:00Z",
  "expires": "2027-12-31T23:59:59Z",
  "renewDays": 30,
  "trial": false,
  "features": { "Cameras": "4", "HubSync": "", "Reports": "" }
}
```

| Field | Meaning |
|---|---|
| `kid` | Which ProductHub key signed it. The product holds the public key for each `kid` it trusts. |
| `lid` | The activation id. Stays the same when the licence is renewed or changed for the same PC. |
| `product` | Must equal the product's own name: `VisionPilot.Setup`, `VisionPilot.Station`, `VisionPilot.Hub`. |
| `fp` | The ids from the request code, copied unchanged. |
| `issued` | ProductHub's clock when it signed. The product trusts this time, not its own clock. |
| `expires` | End of the licence, or `null` for no end. |
| `renewDays` | `0`: an offline licence; it is valid until `expires`. More than `0`: the licence is valid only until `issued + renewDays` and the product renews it online before then (from half that time on). This is how a blocked key stops working. |
| `trial` | A trial issued by ProductHub. The product shows "Trial" and may limit features. |
| `features` | Names with an optional value. A name that is missing means the feature is off. The product reads them as `Has(name)` and `Limit(name)` (a number; missing or not a number: no limit). |

### What the product checks, in this order

1. The text parses and `v` is 1.
2. `kid` is a key it trusts, and the signature is correct for it.
3. `product` is its own name.
4. The PC matches `fp` (section 3).
5. The clock was not set back: the PC's time is not earlier than the latest time it has seen (it keeps that time
   protected on the PC), and not earlier than `issued` minus 1 day.
6. Now is before `expires`, and for `renewDays > 0` before `issued + renewDays`.
7. It is not older than a licence with the same `lid` that this PC has already used (no going back to an old file
   with more features).

## 6. ProductHub online API

HTTPS only. JSON bodies. No password or secret in the product. Address: `https://decimalcorpapi.runasp.net` (`HttpLicenceServer.ProductHub`), used when the setting `Licensing:Server` is empty; set the setting to use another ProductHub.

| Call | Body | Answer |
|---|---|---|
| `POST /api/licensing/v1/activate` | `{ "key": "XXXXX-...", "request": "DREQ1...." }` | `200 { "licence": "DLIC1...." }` |
| `POST /api/licensing/v1/renew` | `{ "licence": "DLIC1....", "request": "DREQ1...." }` | `200 { "licence": "DLIC1...." }` (new `issued`, current features) |
| `POST /api/licensing/v1/deactivate` | `{ "licence": "DLIC1....", "request": "DREQ1...." }` | `200 {}`; the activation slot is free again |

Errors: `4xx { "error": "<code>", "message": "<plain words for the user>" }`. Codes:

| Code | When |
|---|---|
| `unknown_key` | No such key. |
| `key_in_use` | The key already has its limit of PCs, and this PC (same `fp` by the match rule) is not one of them. Activating the same PC again returns its licence. |
| `key_expired` | The key's end date is past. |
| `blocked` | The key or the activation is blocked. On `renew` the product removes its licence. |
| `wrong_product` | The request's product is not the key's product. |
| `bad_request` | The request or licence text does not parse, or its signature is wrong. |

Rules for ProductHub:
- `activate` is limited per IP address and per key (to stop guessing keys).
- `renew` and `deactivate` check the licence signature and that `request.fp` matches the licence's `fp`.
- One key may be activated on as many PCs as its limit allows (default 1). Staff can **release** an activation
  (the slot is free again) and **block** a key or an activation.
- The private key never leaves ProductHub and never goes into a repository. ProductHub keeps it encrypted.

## 7. Offline

1. The product shows the request code and can save it as a `.req` file.
2. The customer sends it to the vendor (email, USB stick, chat).
3. Licensing staff open the key in ProductHub, load the `.req` and download the `.lic` (same checks as
   `activate`; `renewDays` is 0).
4. The customer loads the `.lic` in the product, or pastes its text.

## 8. Keys

- ProductHub creates the P-256 key pair and gives the public key to the products as
  `kid` + `b64u(0x04 || X || Y)` (65 bytes).
- Products list trusted keys in `DecimalCorp.Licensing/TrustedKeys.cs`. To change keys, add the new `kid` in a release,
  sign with it after that release has shipped, and drop the old one later.
- Debug builds also trust the development key `dev-1`. Its private key lives only on the developer PC
  (`%LOCALAPPDATA%\Decimal\Licensing\dev-1.private.txt`), never in a repository. Release builds do not trust it.

## 9. Trial (product side, no server)

A product may allow a trial without any licence (VisionPilot Setup: 30 days). The library keeps the trial start
on the PC, protected with Windows DPAPI and bound to the PC's ids, in two places (`%ProgramData%` and the user's
registry); the earlier start wins, and a copy from another PC does not count. The clock-back rule applies.
Deleting both copies restarts the trial; that is accepted.
