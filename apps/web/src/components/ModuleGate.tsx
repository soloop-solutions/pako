import type { ReactNode } from "react";
import { useIntl } from "react-intl";
import { Link } from "react-router-dom";

import { Card, CardContent, CardDescription, CardHeader, CardTitle } from "@/components/ui/card";
import type { NavModule } from "@/config/nav";
import { useMyAccess } from "@/hooks/useMyAccess";

export function ModuleGate({ module, write = false, children }: { module?: NavModule; write?: boolean; children: ReactNode }) {
  const intl = useIntl();
  const { canSee, canWrite, isLoading } = useMyAccess();
  if (!module) return <>{children}</>;
  if (canSee(module) && (!write || canWrite(module))) return <>{children}</>;
  if (isLoading) return null;
  const readOnly = canSee(module);
  const t = (id: string) => intl.formatMessage({ id });
  return (
    <Card className="max-w-xl" data-testid={readOnly ? "module-read-only" : "module-off"}>
      <CardHeader>
        <CardTitle>{t(readOnly ? "company.moduleReadOnly.title" : "company.moduleOff.title")}</CardTitle>
        <CardDescription>{t(readOnly ? "company.moduleReadOnly.description" : "company.moduleOff.description")}</CardDescription>
      </CardHeader>
      <CardContent>
        <Link className="text-sm text-primary underline" to="/dashboard">
          {t("company.featureOff.back")}
        </Link>
      </CardContent>
    </Card>
  );
}
