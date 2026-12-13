# [OWNER] Request: stock documents for transfers between homes

To: the owner of the stock module (`Inventory*`, `StockDocumentService`, `StockService`).
From: SEF Plan 5 (stock ownership sync), Task 13.
Status: requested, not implemented. Nothing in this request changes the stock module today.

## Why

With stock ownership sync, every warehouse is homed at one PC (or kept on the cloud). A transfer
inside one home stays the existing `Transfer` stock document. A transfer between two homes cannot:
only the PC that owns a warehouse may post stock in it, so the source PC posts the departure and the
destination PC posts the arrival, possibly days later and possibly a different quantity. Between the
two halves the goods are in transit and must stay on the books.

## The ask: two document types, posted on the home PC

| Type | Posted by | Stock | Ledger |
| --- | --- | --- | --- |
| `TransferOut` | the source home PC, in its local database | out of the source warehouse, into a per-warehouse transit location (`LocationUsage.Transit`) | Cr inventory, Dr inter-home clearing account |
| `TransferIn` | the destination home PC, in its local database | out of transit, into the destination warehouse | Dr inventory, Cr inter-home clearing account |

- The clearing account code is to be chosen with the accounting firm. It must be a postable,
  non-control balance-sheet account. After both halves it nets to zero per transfer unless the
  received quantity differs from the shipped one.
- Valuation: `TransferIn` uses the cost that `TransferOut` used. The cloud transfer carries
  quantities only, so carry the cost on the document or look it up by transfer id.
- Lots: both halves carry `lotNumber` per line.
- A `TransferIn` with a different quantity than shipped is allowed. The cloud raises a
  `TransferQuantity` discrepancy. How the difference is booked (loss, write-off) is the
  accounting firm's call.

## Where the poster runs: on the home PC, never on the cloud

The cloud must never post `TransferOut`/`TransferIn`. The warehouses are homed on PCs; a cloud
posting into them would put the stock into the cloud books and is refused by the home guard.

The flow on a home PC (desktop API, `Desktop:Enabled`, paired):

1. The desktop pulls `GET api/sync/master`. Its `Inbox` (`HomeTransferDto`) lists the transfers
   this PC must act on: as source, `Requested` and `Approved`; as destination, `Shipped`. For a
   `Shipped` transfer the lines carry the **shipped** quantities, including any item the out half
   added that was not requested. Plan 5 does not persist the inbox locally and has no desktop UI
   for it. You build both: store the inbox entries in the local database and add a screen with
   ship and receive actions.
2. When the user ships or receives, the desktop calls your `IInterHomeStockPoster` **locally**.
3. Build the `HomeTransfer` you hand to the poster from the inbox DTO **translated to local ids**:
   - `ItemId` and warehouse ids: map each cloud id back to the local id through `sync_id_map`
     (`SyncIdMap`, `EntityType` `Item` / `Warehouse`, `CloudId -> LocalId`).
   - Company: use the **local** company id (`SyncLink.LocalCompanyId`). Desktop and cloud
     company ids differ.
   - `Id` stays the cloud transfer id: it is what the `TransferEvent` reports back.
4. In one database transaction (one `SaveChanges`), the poster:
   - posts the `TransferOut` or `TransferIn` stock document. The sync capture writes its
     `StockPosted` outbox rows in the same `SaveChanges`, as for every other stock document.
   - writes one `sync_outbox` row of kind `TransferEvent` with this payload, using local item ids
     (the uploader translates them to cloud ids, see `IdTranslator`):

     ```json
     { "v": 1, "transferId": "<cloud transfer id>", "half": "out", "lines": [ { "itemId": "...", "lotNumber": null, "quantity": 10 } ] }
     ```

     `half` is `out` for `TransferOut` and `in` for `TransferIn`. `lines` must not be empty.
     Quantities are what was actually shipped or received, zero or positive; a receive of
     nothing sends the lines with quantity 0.
   - makes posting twice impossible: one document per transfer and half.
5. The cloud changes state **only** when it ingests that `TransferEvent`. `out` moves the
   transfer to `Shipped`; `in` moves it to `Received`. The mirror balances move only through the
   `StockPosted` events of your documents, never through the `TransferEvent`. An unacked
   `TransferEvent` is carried into a new epoch like a coupon (new `EventId`, resequenced after the
   `Rebase`), never superseded; ingest is idempotent per transfer and half.

## What Plan 5 already provides

- The seam, `backend/Pako.Api/Services/Sync/IInterHomeStockPoster.cs`:

  ```csharp
  Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct);
  Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct);
  ```

  Return the id of the posted stock document. The default, `UnavailableInterHomeStockPoster`,
  throws `InterHomeTransferUnavailableException` (409 `InterHomeTransferUnavailable`).
  `HomeTransfers.Register` registers it with `TryAddScoped`.
- The cloud state machine, `HomeTransfers`: `Requested -> Approved -> Shipped -> Received`, or
  `Cancelled` from Requested/Approved. Approval comes from the source home
  (`POST api/sync/transfers/{id}/approve`) or from a company user with Inventory + approve.
- Ingest rules for `TransferEvent`:
  - the out half must come from the source home and the in half from the destination home,
    otherwise the batch is `Refused` with `TransferHalfForeign`;
  - an unknown transfer, or one from another company, is `Refused` with `TransferUnknown`;
  - an in half before the out half is ingested is `Refused` with `TransferStateInvalid`;
  - an out half on a `Requested` transfer counts as the source home's approval; an out half on a
    `Cancelled` transfer still ships it and raises a `TransferQuantity` discrepancy;
  - a repeated half is idempotent, and a second out half with different quantities raises a
    `TransferQuantity` discrepancy without changing the shipped quantities;
  - a receive that differs from what was shipped raises a `TransferQuantity` discrepancy per
    line, carrying `TransferId`.
- In transit per transfer = shipped minus received, from the `GET sync/transfers` list response.

## The cloud ship and receive routes are placeholders

`POST api/sync/transfers/{id}/ship` and `/receive` on the cloud are Plan 5 placeholders. They check
the caller's home and the state, then call the cloud's registered poster, which is always
`UnavailableInterHomeStockPoster`, so they answer 409 `InterHomeTransferUnavailable`. **Do not
register your poster on the cloud to make them work.** Either re-point them to the desktop (the
desktop exposes its own local ship/receive actions that call your poster) or retire them.

## What you build

1. The `TransferOut` and `TransferIn` document types, the transit location per warehouse, and the
   postings above, with the clearing account agreed with the accounting firm.
2. An `IInterHomeStockPoster` implementation registered **only on the desktop** (for example in
   the paired-home branch of `Program.cs`, next to the other desktop sync services):

   ```csharp
   builder.Services.AddScoped<IInterHomeStockPoster, StockInterHomePoster>();
   ```

3. Local storage of inbox entries, the id translation in step 3, and the desktop UI with ship and
   receive actions.
4. Tests:
   - `TransferOut_PostsStockToTransit_AndClearingEntry` and `TransferIn_FromTransit_AndClearingEntry`
     (amounts, accounts, lots);
   - `TransferOut_WritesTransferEventAndStockPosted_SameTransaction` (a rollback leaves neither);
   - `TransferOut_Twice_Refused`, `TransferIn_ShortReceipt_PostsReceivedQuantity`;
   - `Poster_TranslatesCloudIdsToLocal_UsesLocalCompany`;
   - an end-to-end sync test: ship on home A, receive on home B, the cloud transfer reaches
     `Received` and the mirror balances match both homes. `SyncTransferTests` already covers the
     cloud half.
