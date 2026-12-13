import { fireEvent, screen, waitFor, within } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import homesFixture from "@/mocks/sync-homes.json";
import fixture from "@/mocks/sync-transfers.json";
import { HomeTransfers } from "@/pages/sync/HomeTransfers";
import { COMPANY, problem, renderPage } from "@/pages/sync/testSupport";
import { chooseOption } from "@/test/chooseOption";

const m = vi.hoisted(() => ({
  syncTransfers: vi.fn(),
  syncCreateTransfer: vi.fn(),
  syncAdminApproveTransfer: vi.fn(),
  syncCancelTransfer: vi.fn(),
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
const ITEM = "11110000-0000-4000-8000-000000000001";
const notice = "Shipping and receiving between PCs is not available yet; the stock module must provide transfer documents.";

beforeEach(() => {
  Object.values(m).forEach((fn) => fn.mockReset());
  m.syncTransfers.mockResolvedValue(fixture);
  m.syncHomes.mockResolvedValue(homesFixture);
  m.listWarehouses.mockResolvedValue([
    { id: "wh-1", code: "W1", name: "Prizren store", isActive: true, isDefault: true },
    { id: "wh-2", code: "W2", name: "Central warehouse", isActive: true, isDefault: false },
  ]);
  m.itemsGET.mockResolvedValue({ items: [{ id: ITEM, code: 1001, name: "Kafe Lavazza", unit: "pcs", trackInventory: true }], total: 1, page: 1, pageSize: 200 });
});

async function fillForm() {
  fireEvent.click((await screen.findAllByRole("button", { name: "New request" }))[0]);
  const dialog = await screen.findByRole("dialog");
  await chooseOption(within(dialog).getByLabelText("From warehouse"), "Prizren store");
  await chooseOption(within(dialog).getByLabelText("To warehouse"), "Central warehouse");
  await chooseOption(within(dialog).getByRole("combobox", { name: "Item" }), /Kafe Lavazza/);
  fireEvent.change(within(dialog).getByLabelText("Quantity"), { target: { value: "4" } });
  return dialog;
}

describe("HomeTransfers", () => {
  it("transfers_requestCreated", async () => {
    m.syncCreateTransfer.mockResolvedValue(ROW);
    renderPage(<HomeTransfers />);
    await screen.findByText("Restock");
    const dialog = await fillForm();
    fireEvent.click(within(dialog).getByRole("button", { name: "Request transfer" }));
    await waitFor(() =>
      expect(m.syncCreateTransfer).toHaveBeenCalledWith(COMPANY, {
        sourceWarehouseId: "wh-1",
        destinationWarehouseId: "wh-2",
        note: undefined,
        lines: [{ itemId: ITEM, lotNumber: undefined, quantity: 4 }],
      }),
    );
    await waitFor(() => expect(m.syncTransfers.mock.calls.length).toBeGreaterThan(1));
  });

  it("transfers_sourceEqualsDestination_blocked", async () => {
    renderPage(<HomeTransfers />);
    await screen.findByText("Restock");
    fireEvent.click(screen.getAllByRole("button", { name: "New request" })[0]);
    const dialog = await screen.findByRole("dialog");
    await chooseOption(within(dialog).getByLabelText("From warehouse"), "Prizren store");
    await chooseOption(within(dialog).getByLabelText("To warehouse"), "Prizren store");
    expect(within(dialog).getByText("The source and destination warehouses must be different.")).toBeInTheDocument();
    expect(within(dialog).getByRole("button", { name: "Request transfer" })).toBeDisabled();
    expect(m.syncCreateTransfer).not.toHaveBeenCalled();
  });

  it("transfers_duplicateItemLot_blocked", async () => {
    renderPage(<HomeTransfers />);
    await screen.findByText("Restock");
    const dialog = await fillForm();
    fireEvent.click(within(dialog).getByRole("button", { name: "Add line" }));
    const combos = within(dialog).getAllByRole("combobox", { name: "Item" });
    await chooseOption(combos[1], /Kafe Lavazza/);
    fireEvent.change(within(dialog).getAllByLabelText("Quantity")[1], { target: { value: "2" } });
    expect(within(dialog).getByText("The same item and lot appear on more than one line.")).toBeInTheDocument();
    expect(within(dialog).getByRole("button", { name: "Request transfer" })).toBeDisabled();
    fireEvent.change(within(dialog).getAllByLabelText("Lot (optional)")[1], { target: { value: "L1" } });
    expect(within(dialog).queryByText("The same item and lot appear on more than one line.")).not.toBeInTheDocument();
    expect(within(dialog).getByRole("button", { name: "Request transfer" })).toBeEnabled();
    expect(m.syncCreateTransfer).not.toHaveBeenCalled();
  });

  it("transfers_unavailableNoticeShown", async () => {
    renderPage(<HomeTransfers />);
    expect(await screen.findByText(notice)).toBeInTheDocument();
  });

  it("transfers_unavailable409IsMappedToNotice", async () => {
    m.syncAdminApproveTransfer.mockRejectedValue(problem(409, "Transfers between shops need an update", "InterHomeTransferUnavailable"));
    renderPage(<HomeTransfers />);
    await screen.findByText("Restock");
    fireEvent.click(screen.getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(screen.getAllByText(notice)).toHaveLength(2));
  });

  it("transfers_cancelConfirms", async () => {
    m.syncCancelTransfer.mockResolvedValue({ ...ROW, state: "Cancelled" });
    renderPage(<HomeTransfers />);
    await screen.findByText("Restock");
    fireEvent.click(screen.getByRole("button", { name: "Cancel transfer" }));
    expect(m.syncCancelTransfer).not.toHaveBeenCalled();
    const dialog = await screen.findByRole("dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Cancel transfer" }));
    await waitFor(() => expect(m.syncCancelTransfer).toHaveBeenCalledWith(COMPANY, ROW.id));
  });

  it("transfers_approveRequested", async () => {
    m.syncAdminApproveTransfer.mockResolvedValue({ ...ROW, state: "Approved" });
    m.syncTransfers.mockResolvedValue({ ...fixture, items: [ROW, { ...ROW, id: "t2", state: "Shipped", cancelledAt: "2026-12-09T06:00:00+00:00" }] });
    renderPage(<HomeTransfers />);
    await screen.findAllByText("Restock");
    expect(screen.getAllByRole("button", { name: "Approve" })).toHaveLength(1);
    expect(screen.getAllByRole("button", { name: "Cancel transfer" })).toHaveLength(1);
    expect(screen.getByText("was cancelled earlier")).toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Approve" }));
    await waitFor(() => expect(m.syncAdminApproveTransfer).toHaveBeenCalledWith(COMPANY, ROW.id));
  });
});
