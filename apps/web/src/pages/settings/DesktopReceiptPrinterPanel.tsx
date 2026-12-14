import { useEffect, useState } from "react";
import { useIntl } from "react-intl";
import type { DesktopPrintBridge, DesktopPrinter } from "@pako/shared";

import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import { Select } from "@/components/ui/select";
import { getPrintBridge } from "@/lib/desktopBridge";

// Empty value in the dropdown: no saved printer, so the Windows default.
const DEFAULT = "";

function Panel({ bridge, canManage }: { bridge: DesktopPrintBridge; canManage: boolean }) {
  const intl = useIntl();
  const [printers, setPrinters] = useState<DesktopPrinter[] | null>(null);
  const [saved, setSaved] = useState<string>(DEFAULT);
  const [status, setStatus] = useState<"idle" | "saved" | "loadError">("idle");

  useEffect(() => {
    let alive = true;
    Promise.all([bridge.listPrinters(), bridge.getReceiptPrinter()])
      .then(([list, current]) => {
        if (!alive) return;
        setPrinters(list);
        setSaved(current ?? DEFAULT);
      })
      .catch(() => alive && setStatus("loadError"));
    return () => {
      alive = false;
    };
  }, [bridge]);

  async function choose(value: string) {
    setSaved(value);
    setStatus("idle");
    try {
      await bridge.setReceiptPrinter(value === DEFAULT ? null : value);
      setStatus("saved");
    } catch {
      setStatus("loadError");
    }
  }

  const options = [
    { value: DEFAULT, label: intl.formatMessage({ id: "pos.print.settings.default" }) },
    ...(printers ?? []).map((p) => ({ value: p.name, label: p.displayName })),
  ];
  // A saved printer that is no longer installed still shows, so the user sees why printing fails.
  if (saved !== DEFAULT && printers && !printers.some((p) => p.name === saved)) options.push({ value: saved, label: saved });

  return (
    <Card>
      <CardHeader>
        <CardTitle>{intl.formatMessage({ id: "pos.print.settings.title" })}</CardTitle>
        <CardDescription>{intl.formatMessage({ id: "pos.print.settings.description" })}</CardDescription>
      </CardHeader>
      <CardContent className="flex max-w-xl flex-col gap-2">
        <label htmlFor="receipt-printer" className="text-sm text-muted-foreground">
          {intl.formatMessage({ id: "pos.print.settings.printer" })}
        </label>
        <Select
          id="receipt-printer"
          value={saved}
          options={options}
          disabled={!canManage || printers === null}
          onValueChange={(v) => void choose(v)}
        />
        {status === "saved" && (
          <p role="status" className="text-sm">
            {intl.formatMessage({ id: "pos.print.settings.saved" })}
          </p>
        )}
        {status === "loadError" && (
          <p role="alert" className="text-sm text-destructive">
            {intl.formatMessage({ id: "pos.print.settings.loadError" })}
          </p>
        )}
      </CardContent>
    </Card>
  );
}

export function DesktopReceiptPrinterPanel({ canManage }: { canManage: boolean }) {
  const bridge = getPrintBridge();
  if (!bridge) return null;
  return <Panel bridge={bridge} canManage={canManage} />;
}
