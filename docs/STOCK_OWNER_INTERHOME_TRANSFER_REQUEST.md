# [OWNER] Request: stock documents for transfers between homes

To: the owner of the stock module (`Inventory*`, `StockDocumentService`, `StockService`).
From: SEF Plan 5 (stock ownership sync), Task 13.
Status: requested, not implemented. Nothing in this request changes the stock module today.

## Why

With stock ownership sync, every warehouse is homed at one PC (or kept on the cloud). A transfer
inside one home stays the existing `Transfer` stock document. A transfer between two homes cannot:
the source PC can only post stock it owns, and the destination PC posts the arrival later, maybe
days later, maybe a different quantity. Between the two halves the goods are in transit and must
stay on the books.

## The ask

Two new stock document types, each posted on the PC that owns the warehouse:

| Type | Posted by | Stock | Ledger |
| --- | --- | --- | --- |
| `TransferOut` | source home | out of the source warehouse, into a per-warehouse transit location (`LocationUsage.Transit`) | Cr inventory, Dr inter-home clearing account |
| `TransferIn` | destination home | out of transit, into the destination warehouse | Dr inventory, Cr inter-home clearing account |

- The clearing account code is to be chosen with the accounting firm. It must be a postable,
  non-control balance-sheet account; after both halves it nets to zero per transfer unless the
  received quantity differs from the shipped one.
- Valuation: `TransferIn` takes the cost `TransferOut` used (the cloud transfer carries quantities
  only; carry cost on the document or look it up by transfer id).
- Lots: both halves carry `lotNumber` per line.
- A `TransferIn` with a different quantity than shipped is allowed. The cloud raises a
  `TransferQuantity` discrepancy; how the difference is booked (loss, write-off) is the accounting
  firm's call.

## What Plan 5 already provides

- `backend/Pako.Api/Services/Sync/IInterHomeStockPoster.cs`:

  ```csharp
  Task<Guid> PostOutAsync(Guid companyId, HomeTransfer t, CancellationToken ct);
  Task<Guid> PostInAsync(Guid companyId, HomeTransfer t, IReadOnlyList<HomeTransferLine> received, CancellationToken ct);
  ```

  Return the id of the posted stock document.
- `UnavailableInterHomeStockPoster`, the default, throws `InterHomeTransferUnavailableException`;
  the routes answer 409 `InterHomeTransferUnavailable`.
- Cloud state machine (`HomeTransfers`): `Requested -> Approved -> Shipped -> Received`, or
  `Cancelled` from Requested/Approved. Shipped and Received change only when the matching
  `TransferEvent` half is ingested from the right home.
- Home inbox: `GET api/sync/master` returns `Inbox` (`HomeTransferDto`): transfers where the PC is
  the source (Requested, Approved) or the destination (Shipped).
- Routes `POST api/sync/transfers/{id}/ship` and `/receive` (body `ReceiveHomeTransferRequest`)
  check the caller's home and then call the poster. They never change cloud state themselves.

## What your poster must do

In the same database transaction as the stock document:

1. Post the document (`TransferOut` or `TransferIn`). Its stock moves are captured as usual and
   reach the cloud as `StockPosted` events. The cloud mirror balances move only through those.
2. Write one `sync_outbox` row of kind `TransferEvent` with this payload (local item ids; the
   uploader translates them to cloud ids):

   ```json
   { "v": 1, "transferId": "<cloud transfer id>", "half": "out", "lines": [ { "itemId": "...", "lotNumber": null, "quantity": 10 } ] }
   ```

   `half` is `out` for `TransferOut` and `in` for `TransferIn`. Quantities are what was actually
   shipped or received, zero or positive. The out half must come from the source home and the in
   half from the destination home, otherwise the cloud refuses the batch (`TransferHalfForeign`).
   An in half before the cloud has seen the out half is refused (`TransferStateInvalid`).
3. Posting twice for the same transfer must be impossible (one document per transfer and half).

## How to register it

`HomeTransfers.Register` uses `TryAddScoped`, so register your implementation before it in
`Program.cs`, or with a plain `AddScoped` after it (the last registration wins):

```csharp
builder.Services.AddScoped<IInterHomeStockPoster, StockInterHomePoster>();
```

## Tests to add (yours)

- `TransferOut_PostsStockToTransit_AndClearingEntry` and `TransferIn_FromTransit_AndClearingEntry`
  (amounts, accounts, lots).
- `TransferOut_WritesTransferEventOutbox_SameTransaction` (rollback leaves neither).
- `TransferOut_Twice_Refused`, `TransferIn_ShortReceipt_PostsReceivedQuantity`.
- An end-to-end sync test: ship on home A, receive on home B, cloud transfer reaches `Received`
  and mirror balances match both homes. `SyncTransferTests` has the cloud half already.
