import { fireEvent, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import fixture from "@/mocks/sync-network-stock.json";
import homesFixture from "@/mocks/sync-homes.json";
import { NetworkStock } from "@/pages/sync/NetworkStock";
import { COMPANY, renderPage } from "@/pages/sync/testSupport";

const m = vi.hoisted(() => ({
  syncNetworkStock: vi.fn(),
  syncNetworkStockExport: vi.fn(),
  syncHomes: vi.fn(),
  listWarehouses: vi.fn(),
  download: vi.fn(),
}));

vi.mock("@/api/client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/api/client")>();
  const { download: _download, ...api } = m;
  void _download;
  return { ...actual, apiClient: { ...actual.apiClient, ...api } };
});

vi.mock("@/pages/reports/helpers", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/pages/reports/helpers")>();
  return { ...actual, downloadFileResponse: m.download };
});

vi.mock("@/context/CompanyContext", () => ({
  useCompany: () => ({ activeCompanyId: "11111111-1111-1111-1111-111111111111" }),
}));

vi.mock("@/hooks/useMyAccess", () => ({
  useMyAccess: () => ({ access: null, isLoading: false, isStaff: false, canSee: () => true, canWrite: () => true, canApprove: () => true }),
}));

const HOME_ROW = fixture.items[0];

beforeEach(() => {
  Object.values(m).forEach((fn) => fn.mockReset());
  m.syncNetworkStock.mockResolvedValue(fixture);
  m.syncHomes.mockResolvedValue(homesFixture);
  m.listWarehouses.mockResolvedValue([
    { id: HOME_ROW.warehouseId, code: "W1", name: "Prizren store", isActive: true, isDefault: true },
    { id: fixture.items[1].warehouseId, code: "W2", name: "Central warehouse", isActive: true, isDefault: false },
  ]);
});

describe("NetworkStock", () => {
  it("networkStock_asOfAndNegativeFilter", async () => {
    const old = new Date(Date.now() - 48 * 3600 * 1000).toISOString();
    m.syncNetworkStock.mockResolvedValue({
      ...fixture,
      items: [{ ...HOME_ROW, quantity: -3, asOf: old }, { ...fixture.items[1], asOf: old }],
    });
    renderPage(<NetworkStock />);
    const negative = await screen.findByText("-3");
    expect(negative.className).toContain("text-destructive");
    expect(screen.getAllByText("Older than 24 h")).toHaveLength(1);
    expect(screen.getByText("Cloud")).toBeInTheDocument();
    expect(m.syncNetworkStock).toHaveBeenLastCalledWith(COMPANY, 1, 50, undefined, undefined, undefined);
    fireEvent.click(screen.getByLabelText("Negative quantities only"));
    await waitFor(() => expect(m.syncNetworkStock).toHaveBeenLastCalledWith(COMPANY, 1, 50, undefined, undefined, true));
  });

  it("networkStock_itemLink", async () => {
    renderPage(<NetworkStock />);
    const link = (await screen.findAllByRole("link", { name: /Kafe Lavazza 250g/ }))[0];
    expect(link).toHaveAttribute("href", `/items?open=${HOME_ROW.itemId}`);
  });

  it("networkStock_exportUsesFilters", async () => {
    m.syncNetworkStockExport.mockResolvedValue({ data: new Blob(), fileName: "network-stock.xlsx" });
    renderPage(<NetworkStock />);
    await screen.findAllByText("Kafe Lavazza 250g", { exact: false });
    fireEvent.click(screen.getByLabelText("Negative quantities only"));
    await waitFor(() => expect(m.syncNetworkStock).toHaveBeenLastCalledWith(COMPANY, 1, 50, undefined, undefined, true));
    fireEvent.click(screen.getByRole("button", { name: "Export to Excel" }));
    await waitFor(() => expect(m.syncNetworkStockExport).toHaveBeenCalledWith(COMPANY, undefined, undefined, true));
    await waitFor(() => expect(m.download).toHaveBeenCalled());
  });
});
