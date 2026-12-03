import { useRef } from "react";
import { PeriodPresetSelect } from "@/components/list/PeriodPresetSelect";
import { useIntl } from "react-intl";

import { PrintButton } from "@/components/shared/PrintButton";

import { Alert, AlertDescription } from "@/components/ui/alert";
import { Button } from "@/components/ui/button";
import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Label } from "@/components/ui/label";
import { Table, TableBody, TableCell, TableHead, TableHeader, TableRow } from "@/components/ui/table";
import { entityPath, partnerPath } from "@/lib/entityLinks";
import { MaybeEntityLink } from "./EntityLink";
import { LinkedRow } from "./LinkedRow";
import { ExportButton, LockNotice } from "./shared";
import { isOnOrBeforeLock } from "./helpers";
import type { usePurchaseBookReport } from "./usePurchaseBookReport";
import { formatReportAmount } from "@/lib/amount";
import { formatDate, formatRate } from "@/lib/format";

export function PurchaseBookTab({ report, companyName, taxLockDate }: { report: ReturnType<typeof usePurchaseBookReport>; companyName: string; taxLockDate: string | undefined }) {
  const intl = useIntl();
  const printRef = useRef<HTMLDivElement>(null);
  const { purchaseBookFrom, setPurchaseBookFrom, purchaseBookTo, setPurchaseBookTo, purchaseBook, purchaseBookPeriod, purchaseBookError, purchaseBookLoading, purchaseBookExporting, loadPurchaseBook, exportPurchaseBook } = report;

  const purchaseBookLocked = !!purchaseBookPeriod && isOnOrBeforeLock(purchaseBookPeriod.to, taxLockDate);


  return (
    <Card ref={printRef}>
      <CardHeader>
        <CardTitle>{intl.formatMessage({ id: "reports.purchaseBook" })}</CardTitle>
        <CardDescription>{companyName}</CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4">
        <div className="flex flex-wrap items-end gap-4">
          <PeriodPresetSelect id="purchase-book-preset" from={purchaseBookFrom} to={purchaseBookTo} onChange={(from, to) => { setPurchaseBookFrom(from); setPurchaseBookTo(to); }} />
          <div className="flex flex-col gap-2">
            <Label htmlFor="purchase-book-from">{intl.formatMessage({ id: "reports.from" })}</Label>
            <Input
              id="purchase-book-from"
              type="date"
              value={purchaseBookFrom}
              onChange={(event) => setPurchaseBookFrom(event.target.value)}
            />
          </div>
          <div className="flex flex-col gap-2">
            <Label htmlFor="purchase-book-to">{intl.formatMessage({ id: "reports.to" })}</Label>
            <Input id="purchase-book-to" type="date" value={purchaseBookTo} onChange={(event) => setPurchaseBookTo(event.target.value)} />
          </div>
          <Button onClick={loadPurchaseBook} disabled={purchaseBookLoading}>
            {purchaseBookLoading ? intl.formatMessage({ id: "reports.loadingReport" }) : intl.formatMessage({ id: "reports.runReport" })}
          </Button>
          {purchaseBook && <ExportButton onClick={() => void exportPurchaseBook()} loading={purchaseBookExporting} />}
          {purchaseBook && <PrintButton contentRef={printRef} landscape />}
        </div>

        {purchaseBookLocked && <LockNotice lockDate={taxLockDate ?? ""} messageId="reports.periodLockedTax" />}

        {purchaseBookError && (
          <Alert variant="destructive">
            <AlertDescription>{purchaseBookError}</AlertDescription>
          </Alert>
        )}

        {purchaseBook && (
          <>
            {purchaseBook.lines.length === 0 ? (
              <p className="text-sm text-muted-foreground">{intl.formatMessage({ id: "reports.bookNone" })}</p>
            ) : (
              <Table>
                <TableHeader>
                  <TableRow>
                    <TableHead>{intl.formatMessage({ id: "reports.bookVendorReference" })}</TableHead>
                    <TableHead>{intl.formatMessage({ id: "reports.bookIssueDate" })}</TableHead>
                    <TableHead>{intl.formatMessage({ id: "reports.bookDocumentType" })}</TableHead>
                    <TableHead>{intl.formatMessage({ id: "common.partner" })}</TableHead>
                    <TableHead>{intl.formatMessage({ id: "reports.bookTaxNumber" })}</TableHead>
                    <TableHead>{intl.formatMessage({ id: "reports.bookFiscalNumber" })}</TableHead>
                    <TableHead>{intl.formatMessage({ id: "reports.bookVatCode" })}</TableHead>
                    <TableHead className="text-right">{intl.formatMessage({ id: "reports.rate" })}</TableHead>
                    <TableHead className="text-right">{intl.formatMessage({ id: "reports.bookNet" })}</TableHead>
                    <TableHead className="text-right">{intl.formatMessage({ id: "reports.bookVat" })}</TableHead>
                    <TableHead className="text-right">{intl.formatMessage({ id: "reports.bookGross" })}</TableHead>
                  </TableRow>
                </TableHeader>
                <TableBody>
                  {purchaseBook.lines.map((line, index) => (
                    <LinkedRow key={`${line.billId}-${line.vatCode}-${index}`} to={entityPath({ kind: line.sourceKind, id: line.sourceId })}>
                      <TableCell>{line.vendorReference ?? "-"}</TableCell>
                      <TableCell className="tabular-nums">{formatDate(line.issueDate)}</TableCell>
                      <TableCell>{line.documentType}</TableCell>
                      <TableCell><MaybeEntityLink to={partnerPath(line.partnerId, "vendor")}>{line.partnerName}</MaybeEntityLink></TableCell>
                      <TableCell>{line.partnerTaxNumber ?? "-"}</TableCell>
                      <TableCell>{line.partnerFiscalNumber ?? "-"}</TableCell>
                      <TableCell>{line.vatCode}</TableCell>
                      <TableCell className="text-right tabular-nums">{formatRate(line.rate)}</TableCell>
                      <TableCell className="text-right tabular-nums">{formatReportAmount(line.netAmount)}</TableCell>
                      <TableCell className="text-right tabular-nums">{formatReportAmount(line.vatAmount)}</TableCell>
                      <TableCell className="text-right tabular-nums">{formatReportAmount(line.grossAmount)}</TableCell>
                    </LinkedRow>
                  ))}
                </TableBody>
              </Table>
            )}
            <div className="flex flex-col items-end gap-1 text-sm">
              <p>{intl.formatMessage({ id: "reports.bookTotalNet" }, { amount: formatReportAmount(purchaseBook.totalNet) })}</p>
              <p>{intl.formatMessage({ id: "reports.bookTotalVat" }, { amount: formatReportAmount(purchaseBook.totalVat) })}</p>
              <p className="font-medium">{intl.formatMessage({ id: "reports.bookTotalGross" }, { amount: formatReportAmount(purchaseBook.totalGross) })}</p>
            </div>
          </>
        )}
      </CardContent>
    </Card>
  );
}
