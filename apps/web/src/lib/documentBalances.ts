import type { DocumentBalanceResponse } from "@pako/shared";

import { API_BASE_URL, authorizedFetch } from "@/api/client";

const CHUNK = 200;
const PARALLEL = 3;

export async function fetchDocumentBalances(
  companyId: string,
  kind: "invoices" | "bills",
  ids: string[],
): Promise<Record<string, DocumentBalanceResponse>> {
  const chunks: string[][] = [];
  for (let i = 0; i < ids.length; i += CHUNK) chunks.push(ids.slice(i, i + CHUNK));
  const result: Record<string, DocumentBalanceResponse> = {};
  let next = 0;
  async function worker() {
    while (next < chunks.length) {
      const chunk = chunks[next++];
      const response = await authorizedFetch(`${API_BASE_URL}/api/companies/${companyId}/${kind}/balances`, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(chunk),
      });
      if (!response.ok) throw new Error(`balances ${response.status}`);
      Object.assign(result, (await response.json()) as Record<string, DocumentBalanceResponse>);
    }
  }
  await Promise.all(Array.from({ length: Math.min(PARALLEL, chunks.length) }, worker));
  return result;
}
