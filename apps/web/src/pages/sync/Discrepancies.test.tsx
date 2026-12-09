import { fireEvent, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import fixture from "@/mocks/sync-discrepancies.json";
import homesFixture from "@/mocks/sync-homes.json";
import { Discrepancies } from "@/pages/sync/Discrepancies";
import { COMPANY, problem, renderPage } from "@/pages/sync/testSupport";
import { chooseOption } from "@/test/chooseOption";

const m = vi.hoisted(() => ({
  syncDiscrepancies: vi.fn(),
  syncAcknowledgeDiscrepancy: vi.fn(),
  syncHomes: vi.fn(),
  listWarehouses: vi.fn(),
  itemsGET: vi.fn(),
}));

vi.mock("@/api/client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/api/client")>();
  return { ...actual, apiClient: { ...actual.apiClient, ...m } };
});

vi.mock("@/context/CompanyContext", () => ({
  useCompany: () => ({ activeCompanyId: "11111111-1111-1111-1111-111111111111" }),
}));

vi.mock("@/hooks/useMyAccess", () => ({
  useMyAccess: () => ({ access: null, isLoading: false, isStaff: false, canSee: () => true, canWrite: () => true, canApprove: () => true }),
}));

const ROW = fixture.items[0];

beforeEach(() => {
  Object.values(m).forEach((fn) => fn.mockReset());
  m.syncDiscrepancies.mockResolvedValue(fixture);
  m.syncHomes.mockResolvedValue(homesFixture);
  m.listWarehouses.mockResolvedValue([{ id: ROW.warehouseId, code: "W1", name: "Main shop", isActive: true, isDefault: true }]);
  m.itemsGET.mockResolvedValue({ items: [{ id: ROW.itemId, code: 1001, name: "Kafe Lavazza", unit: "pcs", trackInventory: true }], total: 1, page: 1, pageSize: 200 });
});

describe("Discrepancies", () => {
  it("discrepancies_acknowledgeWithNote", async () => {
    m.syncAcknowledgeDiscrepancy.mockResolvedValue({ ...ROW, acknowledgedAt: "2026-12-09T09:00:00+00:00" });
    renderPage(<Discrepancies />);
    expect(await screen.findByText("Main shop")).toBeInTheDocument();
    expect(m.syncDiscrepancies).toHaveBeenCalledWith(COMPANY, 1, 50, "open", undefined, undefined);
    expect(screen.getAllByText("Checkpoint mismatch").length).toBeGreaterThan(0);
    fireEvent.click(screen.getByRole("button", { name: "Acknowledge" }));
    fireEvent.change(await screen.findByLabelText("Note"), { target: { value: "Counted by hand" } });
    expect(screen.getByText("985 characters left")).toBeInTheDocument();
    const buttons = screen.getAllByRole("button", { name: "Acknowledge" });
    fireEvent.click(buttons[buttons.length - 1]);
    await waitFor(() => expect(m.syncAcknowledgeDiscrepancy).toHaveBeenCalledWith(COMPANY, ROW.id, { note: "Counted by hand" }));
    await waitFor(() => expect(m.syncDiscrepancies.mock.calls.length).toBeGreaterThan(1));
  });

  it("discrepancies_filterByKind", async () => {
    renderPage(<Discrepancies />);
    await screen.findByText("Main shop");
    await chooseOption(screen.getByLabelText("Kind"), "Transfer quantity differs");
    await waitFor(() => expect(m.syncDiscrepancies).toHaveBeenLastCalledWith(COMPANY, 1, 50, "open", undefined, "TransferQuantity"));
  });

  it("discrepancies_noteTooLong_blocked", async () => {
    renderPage(<Discrepancies />);
    await screen.findByText("Main shop");
    fireEvent.click(screen.getByRole("button", { name: "Acknowledge" }));
    fireEvent.change(await screen.findByLabelText("Note"), { target: { value: "x".repeat(1001) } });
    expect(screen.getByText("The note is longer than 1000 characters.")).toBeInTheDocument();
    const buttons = screen.getAllByRole("button", { name: "Acknowledge" });
    const submit = buttons[buttons.length - 1];
    expect(submit).toBeDisabled();
    fireEvent.click(submit);
    expect(m.syncAcknowledgeDiscrepancy).not.toHaveBeenCalled();
  });

  it("discrepancies_acknowledgedRowShowsWhoWhenNote_andUnknownKindFallsBack", async () => {
    m.syncDiscrepancies.mockResolvedValue({
      ...fixture,
      items: [{ ...ROW, kind: "FutureKind", acknowledgedAt: "2026-12-09T09:00:00+00:00", acknowledgedBy: "Alice Berisha", note: "Checked" }],
    });
    renderPage(<Discrepancies />);
    expect(await screen.findByText("FutureKind")).toBeInTheDocument();
    expect(screen.getByText(/Acknowledged by Alice Berisha on 09\.12\.2026/)).toBeInTheDocument();
    expect(screen.getByText(/Checked/)).toBeInTheDocument();
  });

  it("discrepancies_forbidden_showsError", async () => {
    m.syncDiscrepancies.mockRejectedValue(problem(403, "Forbidden"));
    renderPage(<Discrepancies />);
    expect(await screen.findByText("You do not have permission to view sync discrepancies.")).toBeInTheDocument();
  });
});
