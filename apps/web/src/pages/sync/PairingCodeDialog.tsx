import { useEffect, useState } from "react";
import { Copy } from "lucide-react";
import { useIntl } from "react-intl";
import { toast } from "sonner";

import { Button } from "@/components/ui/button";
import { Dialog, DialogContent, DialogDescription, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { formatCountdown } from "@/pages/sync/homeStatus";

export interface IssuedCode {
  homeName: string;
  code: string;
  expiresAt: string;
}

export function PairingCodeDialog({ issued, onClose }: { issued: IssuedCode; onClose: () => void }) {
  const intl = useIntl();
  const t = (id: string, values?: Record<string, string>) => intl.formatMessage({ id }, values);
  const expiresAt = new Date(issued.expiresAt).getTime();
  const [now, setNow] = useState(() => Date.now());

  useEffect(() => {
    const timer = window.setInterval(() => setNow(Date.now()), 1000);
    return () => window.clearInterval(timer);
  }, []);

  const remaining = expiresAt - now;

  async function copy() {
    try {
      await navigator.clipboard.writeText(issued.code);
      toast.success(t("sync.homes.pairing.copied"));
    } catch {
      return;
    }
  }

  return (
    <Dialog open onOpenChange={(open) => !open && onClose()}>
      <DialogContent className="sm:max-w-md">
        <DialogHeader>
          <DialogTitle>{t("sync.homes.pairing.title")}</DialogTitle>
          <DialogDescription>{t("sync.homes.pairing.description", { name: issued.homeName })}</DialogDescription>
        </DialogHeader>
        <div className="flex items-center justify-between gap-3 rounded-md border bg-muted px-4 py-3">
          <span className="font-mono text-xl font-semibold tracking-widest" data-testid="pairing-code">
            {issued.code}
          </span>
          <Button type="button" variant="outline" size="sm" onClick={copy}>
            <Copy className="size-4" />
            {t("sync.homes.pairing.copy")}
          </Button>
        </div>
        <p className={remaining > 0 ? "text-sm text-muted-foreground" : "text-sm text-warning-foreground"} role="status">
          {remaining > 0 ? t("sync.homes.pairing.expiresIn", { time: formatCountdown(remaining) }) : t("sync.homes.pairing.expired")}
        </p>
        <DialogFooter>
          <Button type="button" onClick={onClose}>
            {t("sync.homes.pairing.done")}
          </Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>
  );
}
