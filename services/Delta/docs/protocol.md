# Delta: how the reimbursement form talks to delta.com

Source: the web-api-discovery capture `www.delta.com/2026-11-29-123218` (sign in, open
`https://www.delta.com/reimbursement/`, add two receipts, submit), the form's own script
(`/reimbursement/26.11.3/browser/main.js`), and live probes on 2026-11-30 over plain HTTP.
The probes sent an honest user agent and no cookies, and uploaded and submitted nothing.

No values from the capture appear here or in the tests. It still holds real booking data
(#195), so the fixtures are invented and keep only the field names and shapes.

## Common headers

The page sends `accept: application/json, text/plain, */*`, plus
`origin: https://www.delta.com` and `referer: https://www.delta.com/reimbursement/`. Each
call family adds its own:

| Family | Headers |
|---|---|
| `/profilebff/utility/*` | `appid: cus`, `channelid: ecom`, `app-type: profile-aws` |
| `/contact-aws/tripSearch` | `appid: DC`, `channelid: TRIPSEARCH`, `transactionid: <uuid>` |
| `/contact-aws/reimbursementform` | `appid: con`, `channelid: ecom`, `transactionid: <uuid>` |
| `/generatepresignedurl/*` | the headers in the steps below; no `appid` |

**User-Agent.** Akamai answers HTTP 444 "Access Denied" when the User-Agent holds a URL:
`Multiplex-Delta/0.1.0 (+https://github.com/…)` is refused, while
`Multiplex-Delta/0.1.0 (personal reimbursement assistant)` and a bare `Multiplex-Delta/0.1.0`
both get 200 (probed 2026-11-30). The client sends the name without a link.

The page also sends Dynatrace tracing headers (`traceparent`, `tracestate`, `x-dtpc`) and
Akamai cookies (`_abck`, `bm_sz`, `AKA_A2`). The client sends none of them, and the probes
answered without them.

## No sign-in needed

The calls below carry no `Authorization` header and need no session cookie. In the capture
the owner happened to be signed in, so the session cookies rode along, but the live probes
show the calls answer without them. The submit is the one call that was not probed: it would
file a real claim.

## Option lists

`POST /profilebff/utility/getOptionList`, body `{"optionTypes":[...]}`, any of
`ADDRESSCOUNTRY`, `CABINTYPE`, `CARRIER`, `LOYALTYFFPROGRAM` or `PHONECOUNTRYCODE`. The answer:

```json
{"status":"SUCCESS","optionList":[{"optionType":"CARRIER","optionInfoList":[{"code":"DL","description":"Delta Air Lines"}]}]}
```

`POST /profilebff/utility/getAddressFields`, body `{"inputData":"US"}` (a country code),
returns each address field's `label`, `regex`, `isRequired` and `isVisible`, plus
`countrySubdivisionCode.stateProvinceList[0].optionInfoList[]` (`code`, `description`).

`GET /content/www/en_US/reimbursement/content-fragments/reimbursement.portaldata.json` is the
form's content. Under `reimbursement.expenseInformation` it holds:

- `currencyList`: ISO currency codes;
- `maxExpenseItem`: 10;
- `fileSection.maxSize` and `fileSection.cumulativeFileSize`: 20 (MB);
- `fileSection.allowedFileType`: `jpeg,jpg,png,pdf,ppt,pptx,csv,docx,doc,xlsx,xls`.

Under `reimbursement.personalInformation.countryHelpModal`, it says the form is for US and
Canada residents only.

## Trip lookup (anonymous)

`POST /contact-aws/tripSearch`. The request body comes from the form's script:

```json
{"searchType":"REC_LOC","firstName":"…","lastName":"…","ticketNum":"…","recordLocatorId":"…","passengersReturned":"SINGLE"}
```

A signed-in page sends `{"passengersReturned":"SINGLE","searchType":"FF_NUM"}` instead, which
needs the session. That answer lists coming trips too, not only flown ones (recorded 2026-11-29). The answer is an array of trips:

```json
[{"recordLocatorId":"ABC123","flightSegments":[{"segmentId":"01","legId":"01","originAirportCode":"LAX","destinationAirportCode":"SEA","flightDepartureDate":"2026-05-01","marketingCarrierCode":"DL","marketingFlightNum":"0123","passengers":[{"ticketNum":"0061234567890"}]}]}]
```

No match is still HTTP 200, but the body is an error list (probed live):
`[{"errorList":[{"code":"CON40000","message":"No past and future trip found"}]}]`.

## My Trips (#512)

Delta's My Trips pages read bookings from `POST https://mytrips-api.delta.com/v1/mytrips/travelreservations`
(headers `appid: WEB`, `channelid: MyTrip`, a `transactionid` GUID). Seen in the 2026-12-20 recordings:

- **Lookup by confirmation number.** Body `{using, confirmationNum, givenNames, surname}` (or `encryptedConfirmationNum`
  when the page came from a link). A lookup by encrypted number was recorded with no `authorization` header. Every
  recorded lookup by plain number was signed in, so whether Delta takes one from a guest is not settled (#572). The
  answer (HTTP 201) echoes the request as `travelReservationRequest` and lists `travelReservations[]`, each with
  `reservation` (booking reference, trip type, ticketed, created), `trips[].segments[].legs[]` (flight, carriers, fare
  basis, cabin, aircraft, times, terminals, status) and `passengers[]` (names, tickets, seats per leg, check-in). An
  empty list means no such booking; a bad request answers HTTP 400 `{"errors":[{code, message}]}`.
- **The member's list.** The upcoming-trips page, signed in, sends `using: LOYALTYNUM` with a bearer token; the
  answer lists each booking's reference and first departure only. The page then looks each one up as above.
- **How the lookup gets to the trip details page** (#569). Delta's Find Trip form (`/my-trips/search`) stores
  `trip_request` = `{app:"ft", recordLocator, firstName, lastName, searchType:"confirmationNo"}` in session storage and
  opens `/my-trips/trip-details` with no query. The page sends that as `confirmationNum`. A link with
  `?recordLocator=…&firstName=…&lastName=…` is different: its `recordLocator` is a value Delta encrypted (44 characters),
  sent as `encryptedConfirmationNum`. The plain number there makes the service answer HTTP 500 (2027-01-01).
- **The encrypted number.** After a lookup the page posts `/v1/encrypt/{reservationResourceId}` on the same host. The
  answer holds `recordLocator` (encrypted), `passengers[]` (firstName, lastName, ...) and `trips`. The page builds its
  links from it, the cancel link included.
- **Signed out**, `/my-trips/upcoming-trips` sends the browser to `/my-trips/search` and never calls the trip service.
  A lookup the page cannot show goes to `/my-trips/search?errorCodes=<code>`, with the first `errors[].code` of the
  answer, or `0` when it has none. The page leaves at once, so the answer's body is often gone before the server can
  read it. The server reads the code from that address, and Delta's message for it from the page (#572).
- Probed 2026-12-23 from a workstation over plain HTTPS with made-up values: the first call reached the service (HTTP 400,
  a validation error); the next three, seconds later, got Akamai's HTTP 444 "Access Denied". So the server reads
  trips in Delta's own page in its browser, as it searches (#496), inside the same 30-minute pause after a refusal.

## Google Flights hand-off (#516)

From recording S3 (2026-12-21, signed in, nothing bought). Its Delta side, narrowed to the hand-off and checkout calls, passes the leak gate. Paths and names only.

1. Google Flights' "Book with Delta" posts to its own click tracker, then sends the browser to
   `GET www.delta.com/flight-search/search` with `cabin, paxCount, price, tripType, exitCountry, currencyCd, fareBasis,
   vendorRedirectFlag, vendorID, itinSegment[n], numOfSegments, mkcpgn`.
   - `itinSegment[n]` is `trip:bookingClass:from:to:carrier:flight:MON:DD:YYYY:hhA|P` (the hour of departure, A or P).
   - `fareBasis` is one code per direction, joined by `:`.
2. Delta answers 302 to `/flightsearch/search`. Its page posts the same values, plus `vendorReferrerUrl`, to
   `POST /shop/deeplink`. The answer holds `selectedItinerary`:
   - `trip[].flightSegment[]` with `marketingCarrier, marketingFlightNum, operatingCarrier, originAirportCode,
     destAirportCode, schedDepartLocalTs, schedArrivalLocalTs, stopCount, marketingCos, flightLeg[].aircraft.fleetName`;
   - `fare[]` with `brandByFlightLeg[].{flightSegmentId, brandName}`, `fareRestrictionByFlightSeg[].fareBasisCode[]`,
     `refundable, changeable, seatsAvailableCount, totalPrice.currency.{amount, code}`.
3. The page moves to `/purchase/flights/trip-summary?cartId=...` and posts `POST /checkout/tripTotalForAllPax`
   {appID, channelID, cartId, currencyCode, offerId}. The answer holds `totalAmountDue`, `subTotalWithoutTax` and
   `taxTotalsAndLineItems.totalTaxAndFees`.
4. Later pages (not read by the tool): `checkout/retrievecart`, `checkout/customer`, `populatePassengers`,
   `savePassengers`, `saveContactInfo`, `eligibility/upgradeEligibilityInfo`, then `/purchase/flights/express-checkout`.

The tool `delta_skymiles_prepare_booking` opens a checked link (rebuilt from the parameters above alone) in Delta's own
page on the person's saved profile, reads steps 2 and 3 and clicks nothing. It shares the one-page-at-a-time turn and
the shield pause with the trip pages.

## Trip cancel (#518)

Recorded 2026-12-20, signed in: two cancel previews and one cancel. Paths and names only.

1. Delta's cancel page `www.delta.com/cancel-trip?firstname=&lastname=&recordlocator=` posts
   `POST /newtripcancel/orders` with `{firstName, lastName, mockResponse:false, recordLocator}`. In the address and the
   body, `recordLocator` is the encrypted number and the name is `passengers[0]`, both from the trip page's `/v1/encrypt`
   answer (#569); with the plain number the page finds no booking. The answer holds:
   - `orderInfo`: orderId, refundTransactionId, recordLocator (the plain number), refundable, riskFreeCancellation,
     noRefundCancelEligible, isMixedCompEligible, itineraryType, orderBookingType, emailAddress.
   - `passengerList[]`: names, passengerId, `accountableDocumentList[]` (document number, base fare, taxInfos, refundable).
   - `refundOptionList[]`: optionType (`ECREDIT`, `REFUND_TO_OFOP`), selected, `flightRefundList[]` with refundType
     ("Delta eCredit", "Credit Card"), `currencyPrice`, `refundFee`, ecreditExpDate and formOfPayment
     (fopDesc, lastFourDigits).
   - `totalRefundSummary.totalRefundAmount.currencyPrice` and `tripList[]` (trips with `flightSegmentLegInfoList[]`).
2. "Confirm Cancellation" posts `POST /newtripcancel/cancel`. Its body is built from that preview: the orderInfo
   fields above, the chosen `optionType`, `passengerDocuments[]` (each passenger with `accountableDocuments[]`),
   `tripList` as given, `originalPaxCount`, `paymentReferenceId: null`, `mockResponse: false`. Its `recordLocator` is
   the encrypted number from the page's address, not the preview's plain one. The answer holds
   recordLocator, orderID, refundOption, `fopRefunds[]` (amount, formOfPayment), `passengerReceipts[]`
   (cancelAuthCode, refundDate) and email.

Checked against the verified reference of the recorded cancel: the cancel call carries no `Authorization` header (the
page sends only its cookies and the usual browser headers, with `content-type` and `accept`); its body has exactly the
15 top-level keys above (no `refundable`); `tripList` equals the preview's; each accountable document carries the
preview's seven fields; `originalPaxCount` equals the number of passengers. The server never guesses a missing value:
when one is absent from the preview, it sends nothing.

The tools read step 1 from Delta's own page. The cancel tool sends step 2 from that page only with the preview's
one-time token, and only when the fresh preview still matches it (order, option, amounts). Tests replay invented
data; no test sends step 2 to delta.com.

## Receipts

Expenses are 1 to 10, with one receipt file each. Upload happens before the submit.

1. `GET /generatepresignedurl/getpresignedURL`, one call for all files, with these headers:
   - `bucketname: commentsandcomplaints-capability-cs-aws-prod`;
   - `foldername:` (empty);
   - `object_keys`: the files' names, joined with `;`;
   - `presignedurlcount`: the number of files.

   The answer has one entry per file:
   `[{"url":"<encrypted>","channels":"<opaque 64-char token>","status":"SUCCESS"}]`.
2. `GET /generatepresignedurl/decryption`, header `decrypt: <url from step 1>`, once per file.
   The answer is `{"decryption_value":"https://commentsandcomplaints-capability-cs-aws-prod.s3.amazonaws.com/<key>?X-Amz-…&X-Amz-Expires=300…"}`,
   an S3 presigned `PUT` URL that lasts five minutes. A missing header gets HTTP 400 with
   the plain-text body `Decrypted variable should not be null or empty`.
3. `PUT <decryption_value>`, with the file's bytes and `content-type` set to the file's type.
   S3 answers 200 with an ETag.
4. The submit names each file by the `channels` token from step 1. The file attachment's
   `name` and the expense's `attachmentName` both carry that token.

The page sends the files in the order of the expenses.

## Submit

`POST /contact-aws/reimbursementform`. This is the body the page builds; the values are
invented:

```json
{
  "customer": {
    "name": {"firstName":"Pat","lastName":"Doe","middleName":"","prefix":"","suffix":""},
    "emailAddress": "pat@example.com",
    "frequentFlyer": {"is360":false,"tierLevel":"","availableMiles":"","programCode":"DL","accountNum":"1234567890"},
    "phone": {"countryCode":"US","phoneNum":"2065550100"},
    "mailingAddress": {"addressLine1":"1 Main St","addressLine2":"","cityLocalityName":"Seattle","areaTerritoryPrefecture":"","countryCode":"US","countrySubdivisionCode":"WA","districtTownName":"","postalCode":"98101"}
  },
  "commentOrComplaint": {
    "isReplyNeeded": true, "additionalDetailsText": "",
    "originatingPageUrl": "https://www.delta.com/reimbursement/",
    "submitDate": "Sun Nov 29 2026", "submitTime": "13:00:41 GMT-0800 (Pacific Standard Time)",
    "formLanguage": "EN",
    "fileAttachments": [{"name":"<channels token>","contentType":null,"content":null,"size":null}],
    "levels": [{"level1Category":"CP","level2Categories":["CKI"]}]
  },
  "flights": [{"flightDepartureDate":"05/01/2026","originAirportCode":"LAX","destinationAirportCode":"SEA","marketingCarrier":{"code":"DL","flightNum":"123"},"operatingCarrier":{"code":"DL","flightNum":"123"},"recordLocatorId":"ABC123","bookingCabinClass":""}],
  "passengers": [{"name":{"firstName":"Pat","lastName":"Doe"},"frequentFlyerStatus":{"tierLevel":"","availableMiles":"","programCode":"DL","accountNum":"1234567890","lifetimeMiles":""},"ticketNum":""}],
  "passengerSeats": [],
  "reimbursementExpenses": [{"attachmentName":"<channels token>","expenseType":"Hotel","expenseAmount":"189","expenseCurrency":"USD"}],
  "numberOfPassengersImpacted": "1",
  "caseType": "Care Expense",
  "recipient": "PHOENIX"
}
```

- `expenseType` is one of `Hotel`, `Transportation` or `Meal`.
- `expenseAmount` is digits with up to two decimal places, and not zero.
- `numberOfPassengersImpacted` is 1 to 9.
- `submitDate` is JavaScript's `Date.toDateString()`, and `submitTime` is `Date.toTimeString()`.
- `flightDepartureDate` is `MM/DD/YYYY`.
- `levels`, `caseType` and `recipient` are constants in the page's script.
- The page sends `fileAttachments[].contentType`, `content` and `size` as `null`, because the
  bytes went to S3.

The answer:
`{"caseId":"<18 chars>","caseNumber":"<8 digits>","emailId":"…","firstName":"…","lastName":"…","status":"SUCCESS"}`.

## Sign-in (documented, not used)

`signin.delta.com` runs PingFederate. The steps, as captured:

1. `GET /as/authorization.oauth2` with `client_id=deltacom`, `response_type=code`,
   `scope=openid`, `response_mode=pi.flow` and PKCE S256. The answer is a flow in state
   `IDENTIFIER_REQUIRED` with `showCaptcha: true` and `captchaProviderType: "PingOne Protect"`.
2. `POST /pf-ws/authn/flows/{id}`, content type `application/vnd.pingidentity.submitIdentifier+json`,
   body `{identifier, captchaResponse}`. The flow moves to `USERNAME_PASSWORD_REQUIRED`.
3. `POST` the same flow, content type `…checkUsernamePassword+json`, body
   `{username, password, rememberMyUsername, thisIsMyDevice}`. The flow reaches `COMPLETED`
   with `authorizeResponse.code`.
4. `POST /as/token.oauth2`: `grant_type=authorization_code`, `code`, `code_verifier` and
   `client_id`. The answer has an `access_token` (`expires_in` 1799), an `id_token` and no
   refresh token.
5. `POST www.delta.com/login/login/loginAndGetDashBrdData` with `Authorization: Bearer …`.
   It sets the `www.delta.com` session cookies `xssid`, `xssidsec`, `isin`, `clflg` and `pref`.

**Refresh:** the page runs step 1 again on its own. While the PingFederate cookie `EAM` is
alive, the flow comes back as `DEVICE_PROFILE_REQUIRED` (PingOne Protect). The page posts
`submitDeviceProfile` (`{signalsSdkDeviceProfile}`), gets a code, and trades it at step 4 for
a new 30-minute token. Both the captcha response and the device profile come from PingOne
Protect's script in the page, so signing in and refreshing need that script running in a
browser. Signed in, the page also uses:

- `GET /profilebff/customer`: the profile;
- `POST /contact-aws/tripSearch` with `FF_NUM`: the account's trips;
- `POST /profilebff/customer/validateAccount` with `{ffProgramCode, ffNumber, firstName, lastName}`.

None of these is needed to request a reimbursement.

## Flight shopping and the SkyMiles account (#343)

Recorded 2026-12-20 (scrubbed references only). No personal value is copied here; the client ids below are Delta's public OAuth client ids.

- Flight search, price calendar and flexible dates are one GraphQL call:
  `POST https://offer-api-prd.delta.com/prd/rm-offer-gql`, `gqlSearchOffers(offerSearchCriteria)`, with the headers
  `airline: DL`, `applicationid: XF`, `channelid: DCOM`, `x-app-type: dcom-shop` and `x-app-route` set to `search`,
  `calendar` or `dates`. The three query texts are kept as Delta's pages send them (`src/Delta/Shop/*.graphql`).
- The SkyMiles account: `POST https://www.delta.com/login/login/getDashBrdData` with `{}`. Delta's page worker
  (`/skymiles/login-sw.js`) adds the bearer token to it.
- Sign-in is PingFederate at `signin.delta.com` (`/as/authorization.oauth2?response_mode=pi.flow`, then
  `/as/token.oauth2`), guarded by PingOne Protect, which needs Delta's own page script. Each client id mints its own
  token: `deltacom` for www.delta.com, `xz3hnwb67dvpC42ysjma8ulR` for the shopping API (minted on the search-results
  and flexible-dates pages). Delta ends the session after about 30 minutes.
- Probed 2026-12-21 from a server over plain HTTPS with this client's User-Agent and no browser cookies: the
  reimbursement form's calls and the brand catalogue answer 200; the flight search answers HTTP 444 "Access Denied"
  (Akamai), with or without Origin and Referer. Whether a signed-in session's cookies and token get a search through
  is the first sign-in's test.
- The signed-in connector never keeps or replays Akamai Bot Manager's cookies (`_abck`, `bm_*`, `ak_bmsc`): they are
  the browser's pass through the shield. A 444, or a 403 that is the shield's HTML page, is reported as a block and
  starts no renewal.
- **Rapid-search limit (2026-12-23, #509).** In a real signed-in browser, Delta answered about ten rapid searches,
  then its page showed error `#SFAF052_444` and stopped answering searches. The server therefore paces every Delta
  search (search, price calendar, flexible dates, every person): at least 30 seconds apart and at most 6 in any 10
  minutes, the gap counted from the end of the last search. One search can be up to three of Delta's calls (dates,
  then search or calendar, then nonstop); the cap counts searches. After a 444 or `SFAF052_444` (seen on the search
  call or on the page while it waits), it sends Delta no search for 30 minutes and never retries. The pace and the
  cool-down live in memory, so a redeploy clears them.
- **Upgrade certificates need a sign-in (2026-12-23, #509).** Signed in, a sweep of SEA-ICN for May 2027 showed GUC
  offers on every day checked (for example Delta One with a GUC on a Premium Select fare). The same searches as a
  guest show no certificate offer anywhere: `globalUpgradeCertificateLegStatus` and its regional twin come back
  empty. Certificate status is meaningful only in an answer priced for a signed-in member.
