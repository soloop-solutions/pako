import { useQuery } from "@tanstack/react-query";
import { ApiException } from "@pako/shared";

import { apiClient } from "@/api/client";
import { useCompany } from "@/context/CompanyContext";
import { useWarehouses } from "@/hooks/useStock";

export function problemCode(err: unknown): string | null {
  if (!(err instanceof ApiException) || !err.response) return null;
  try {
    const parsed = JSON.parse(err.response);
    return parsed && typeof parsed === "object" && typeof parsed.code === "string" ? parsed.code : null;
  } catch {
    return null;
  }
}

export function useHomeNames() {
  const { activeCompanyId } = useCompany();
  const query = useQuery({
    queryKey: ["sync-home-names", activeCompanyId],
    queryFn: async () => (await apiClient.syncHomes(activeCompanyId as string, 1, 200)).items,
    enabled: !!activeCompanyId,
    staleTime: 60_000,
  });
  const homes = query.data ?? [];
  return { homes, name: (id: string | undefined | null) => homes.find((h) => h.id === id)?.name };
}

export function useWarehouseNames() {
  const query = useWarehouses();
  const warehouses = query.data ?? [];
  return { warehouses, name: (id: string | undefined | null) => warehouses.find((w) => w.id === id)?.name };
}

export function useItemNames() {
  const { activeCompanyId } = useCompany();
  const query = useQuery({
    queryKey: ["sync-item-names", activeCompanyId],
    queryFn: async () => (await apiClient.itemsGET(activeCompanyId as string, 1, 200, undefined, undefined)).items,
    enabled: !!activeCompanyId,
    staleTime: 60_000,
  });
  const items = query.data ?? [];
  return {
    label: (id: string | undefined | null) => {
      const item = items.find((i) => i.id === id);
      return item ? `${item.code} · ${item.name}` : undefined;
    },
  };
}
