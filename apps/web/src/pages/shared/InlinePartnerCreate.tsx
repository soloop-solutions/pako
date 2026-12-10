import { useMemo, useState } from "react";
import { useIntl } from "react-intl";
import { useMutation, useQuery } from "@tanstack/react-query";
import type { AccountResponse, PartnerResponse } from "@pako/shared";

import { apiClient } from "@/api/client";
import { PartnerRegisterForm, type PartnerRegisterFormFields } from "@/pages/partners/PartnerRegisterForm";
import { partnerFormError, type PartnerFormError } from "@/pages/partners/partnerError";

interface InlinePartnerCreateProps {
  companyId: string;
  role: "customer" | "vendor";
  initialName?: string;
  onCreated: (id: string) => void;
  onDirtyChange?: (dirty: boolean) => void;
}

export function InlinePartnerCreate({ companyId, role, initialName, onCreated, onDirtyChange }: InlinePartnerCreateProps) {
  const intl = useIntl();
  const [mutationError, setMutationError] = useState<PartnerFormError | null>(null);

  const accountsQuery = useQuery({
    queryKey: ["accounts", companyId],
    queryFn: () => apiClient.accountsAll(companyId),
    enabled: !!companyId,
    staleTime: 60_000,
  });
  const accounts = useMemo<AccountResponse[]>(() => accountsQuery.data ?? [], [accountsQuery.data]);

  const createMutation = useMutation({
    mutationFn: async (fields: PartnerRegisterFormFields) => {
      return apiClient.partnersPOST(companyId, {
        name: fields.name,
        taxNumber: fields.taxNumber ?? undefined,
        isCustomer: fields.isCustomer,
        isVendor: fields.isVendor,
        fiscalNumber: fields.fiscalNumber ?? undefined,
        isVatRegistered: fields.isVatRegistered,
        vatNumber: fields.vatNumber ?? undefined,
        receivableAccountId: fields.receivableAccountId ?? undefined,
        payableAccountId: fields.payableAccountId ?? undefined,
        defaultSaleTaxDefinitionId: fields.defaultSaleTaxDefinitionId ?? undefined,
        defaultPurchaseTaxDefinitionId: fields.defaultPurchaseTaxDefinitionId ?? undefined,
        defaultRevenueAccountId: fields.defaultRevenueAccountId ?? undefined,
        defaultExpenseAccountId: fields.defaultExpenseAccountId ?? undefined,
        paymentTermDays: fields.paymentTermDays ?? undefined,
        creditLimit: fields.creditLimit ?? undefined,
        priceListId: fields.priceListId ?? undefined,
        priceTier: fields.priceTier,
        overdueBlockDays: fields.overdueBlockDays ?? undefined,
        email: fields.email ?? undefined,
        phone: fields.phone ?? undefined,
        contactPerson: fields.contactPerson ?? undefined,
        streetAddress: fields.streetAddress ?? undefined,
        city: fields.city ?? undefined,
        postalCode: fields.postalCode ?? undefined,
        country: fields.country ?? undefined,
      });
    },
    onSuccess: (created) => {
      setMutationError(null);
      onCreated(created.id);
    },
    onError: (err: unknown) => {
      const fallbackKey = role === "customer" ? "partnerForm.createCustomerError" : "partnerForm.createVendorError";
      setMutationError(partnerFormError(err, intl.formatMessage({ id: fallbackKey })));
    },
  });

  return (
    <PartnerRegisterForm
      key={initialName}
      mode="create"
      accounts={accounts}
      initial={initialName ? { name: initialName } as PartnerResponse : undefined}
      submitting={createMutation.isPending}
      error={mutationError?.message ?? null}
      errorOnTaxNumber={mutationError?.taxNumber ?? false}
      onSubmit={(fields) => createMutation.mutate(fields)}
      role={role}
      createButtonLabelKey={role === "customer" ? "partnerForm.addCustomer" : "partnerForm.addVendor"}
      onDirtyChange={onDirtyChange}
    />
  );
}
