import { useIntl } from "react-intl";

import { cn } from "@/lib/utils";
import { formatUnsentAge, isUnsentOverdue, useDesktopSyncApiStatus } from "@/lib/desktopSync";

export function TillSyncStatus({ className }: { className?: string }) {
  const intl = useIntl();
  const { data } = useDesktopSyncApiStatus();
  if (!data?.paired) return null;
  const overdue = isUnsentOverdue(data.oldestUnsentAt);
  const age = formatUnsentAge(data.oldestUnsentAt, intl);
  const text =
    data.unsent > 0 && age
      ? intl.formatMessage({ id: "sync.till.unsentAge" }, { count: data.unsent, age })
      : intl.formatMessage({ id: "sync.till.unsent" }, { count: data.unsent });
  return (
    <span className={cn("shrink-0 text-xs", overdue ? "text-warning-foreground" : "text-muted-foreground", className)} role="status" data-testid="till-sync-status">
      {text}
    </span>
  );
}
