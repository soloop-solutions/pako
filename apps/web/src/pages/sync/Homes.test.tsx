import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { act, fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { ApiException } from "@pako/shared";
import type { ReactNode } from "react";
import { MemoryRouter, Route, Routes } from "react-router-dom";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { ConfirmProvider } from "@/components/ui/confirm-dialog";
import { IntlProviderWrapper } from "@/i18n/IntlProviderWrapper";
import homesFixture from "@/mocks/sync-homes.json";
import warehouseHomesFixture from "@/mocks/sync-warehouse-homes.json";
import { HomeDetail } from "@/pages/sync/HomeDetail";
import { Homes } from "@/pages/sync/Homes";
import { chooseOption } from "@/test/chooseOption";

const COMPANY = "11111111-1111-1111-1111-111111111111";
const HOME = homesFixture.items[0];
const WH1 = warehouseHomesFixture[0].warehouseId;

const m = vi.hoisted(() => ({
  syncHomes: vi.fn(),
  syncCreateHome: vi.fn(),
  syncPairingCode: vi.fn(),
  syncRevokeHome: vi.fn(),
  syncHomeSettings: vi.fn(),
  syncWarehouseHome: vi.fn(),
  syncWarehouseHomes: vi.fn(),
  listWarehouses: vi.fn(),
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

let lastQueryClient: QueryClient;

function renderWith(children: ReactNode, entry = "/sync/homes") {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  lastQueryClient = queryClient;
  return render(
    <MemoryRouter initialEntries={[entry]}>
      <IntlProviderWrapper>
        <QueryClientProvider client={queryClient}>
          <ConfirmProvider>
            <Routes>
              <Route path="/sync/homes" element={children} />
              <Route path="/sync/homes/:homeId" element={children} />
            </Routes>
          </ConfirmProvider>
        </QueryClientProvider>
      </IntlProviderWrapper>
    </MemoryRouter>,
  );
}

const problem = (status: number, title: string) =>
  new ApiException(title, status, JSON.stringify({ title, status, code: "X" }), {}, null);

beforeEach(() => {
  Object.values(m).forEach((fn) => fn.mockReset());
  m.syncHomes.mockResolvedValue(homesFixture);
  m.syncWarehouseHomes.mockResolvedValue([]);
  m.listWarehouses.mockResolvedValue([
    { id: WH1, code: "W1", name: "Main shop", isActive: true, isDefault: true },
    { id: "wh-2", code: "W2", name: "Depot", isActive: true, isDefault: false },
  ]);
});

describe("Homes", () => {
  it("homes_listsStatusFromFixture", async () => {
    m.syncHomes.mockResolvedValue({
      ...homesFixture,
      items: [
        { ...HOME, heldMasterRows: 4, clockSkew: true, fiscalAttention: true, unsentOld: true },
        { ...HOME, id: "h2", name: "Peja depot", offline: true, lastSeenAt: undefined, heldMasterRows: 0 },
      ],
      total: 2,
    });
    renderWith(<Homes />);
    expect(await screen.findByText("Prizren store")).toBeInTheDocument();
    expect(m.syncHomes).toHaveBeenCalledWith(COMPANY, 1, 50);
    expect(screen.getByText("Online")).toBeInTheDocument();
    expect(screen.getByText("Offline")).toBeInTheDocument();
    expect(screen.getByText("Clock off")).toBeInTheDocument();
    expect(screen.getByText("Fiscal needs attention")).toBeInTheDocument();
    expect(screen.getByText("Unsent for over 1 h")).toBeInTheDocument();
    expect(screen.getByText("4 master rows held")).toBeInTheDocument();
    expect(screen.getAllByText("3").length).toBeGreaterThan(0);
  });

  it("homes_serverFlagsDriveChips_notRawFields", async () => {
    m.syncHomes.mockResolvedValue({ ...homesFixture, items: [{ ...HOME, clockSkewMs: 9_999_999, fiscal: { ...HOME.fiscal, overdue: 5 }, clockSkew: false, fiscalAttention: false }] });
    renderWith(<Homes />);
    await screen.findByText("Prizren store");
    expect(screen.queryByText("Clock off")).not.toBeInTheDocument();
    expect(screen.queryByText("Fiscal needs attention")).not.toBeInTheDocument();
  });

  it("homes_showsAppVersion", async () => {
    m.syncHomes.mockResolvedValue({ ...homesFixture, items: [{ ...HOME, appVersion: "1.4.2" }] });
    renderWith(<Homes />);
    expect(await screen.findByText("1.4.2")).toBeInTheDocument();
  });

  it("homes_emptyState", async () => {
    m.syncHomes.mockResolvedValue({ items: [], total: 0, page: 1, pageSize: 50 });
    renderWith(<Homes />);
    expect(await screen.findByText("No homes yet")).toBeInTheDocument();
    expect(screen.getAllByRole("button", { name: "Create home" }).length).toBeGreaterThan(0);
  });

  it("homes_forbidden_showsError", async () => {
    m.syncHomes.mockRejectedValue(problem(403, "Forbidden"));
    renderWith(<Homes />);
    expect(await screen.findByRole("alert")).toHaveTextContent("You need approve access to Inventory to manage sync homes.");
  });

  it("homes_pairingCode_shownOnce", async () => {
    m.syncPairingCode.mockResolvedValue({ code: "ABCD-2345", expiresAt: new Date(Date.now() + 10 * 60_000).toISOString() });
    renderWith(<Homes />);
    await screen.findByText("Prizren store");
    fireEvent.click(screen.getByRole("button", { name: "New pairing code" }));
    const dialog = await screen.findByRole("dialog", { name: "Pairing code" });
    expect(within(dialog).getByText("ABCD-2345")).toBeInTheDocument();
    expect(within(dialog).getByText(/Expires in 1\d:\d\d|Expires in 0?9:\d\d/)).toBeInTheDocument();
    expect(within(dialog).getByRole("button", { name: "Copy code" })).toBeInTheDocument();
    expect(m.syncPairingCode).toHaveBeenCalledWith(COMPANY, HOME.id);
    expect(m.syncPairingCode).toHaveBeenCalledTimes(1);
  });

  it("homes_createDialog_codeNotRetainedAfterClose", async () => {
    m.syncCreateHome.mockResolvedValue({ ...HOME, id: "new-home", name: "Gjakova" });
    m.syncPairingCode.mockResolvedValue({ code: "ZZZZ-9999", expiresAt: new Date(Date.now() + 600_000).toISOString() });
    renderWith(<Homes />);
    await screen.findByText("Prizren store");
    fireEvent.click(screen.getAllByRole("button", { name: "Create home" })[0]);
    const create = await screen.findByRole("dialog", { name: "Create home" });
    fireEvent.change(within(create).getByLabelText("Name"), { target: { value: "Gjakova" } });
    fireEvent.click(within(create).getByRole("button", { name: "Create" }));
    const pairing = await screen.findByRole("dialog", { name: "Pairing code" });
    expect(within(pairing).getByText("ZZZZ-9999")).toBeInTheDocument();
    expect(m.syncCreateHome).toHaveBeenCalledWith(COMPANY, { name: "Gjakova" });
    expect(m.syncPairingCode).toHaveBeenCalledWith(COMPANY, "new-home");
    fireEvent.click(within(pairing).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    expect(screen.queryByText("ZZZZ-9999")).not.toBeInTheDocument();
    expect(document.body.textContent).not.toContain("ZZZZ-9999");
    await waitFor(() => expect(JSON.stringify(lastQueryClient.getMutationCache().getAll().map((x) => x.state.data))).not.toContain("ZZZZ-9999"));
  });

  it("homes_pairingCode_clearedFromMutationCacheOnClose", async () => {
    m.syncPairingCode.mockResolvedValue({ code: "ABCD-2345", expiresAt: new Date(Date.now() + 10 * 60_000).toISOString() });
    renderWith(<Homes />);
    await screen.findByText("Prizren store");
    fireEvent.click(screen.getByRole("button", { name: "New pairing code" }));
    const dialog = await screen.findByRole("dialog", { name: "Pairing code" });
    fireEvent.click(within(dialog).getByRole("button", { name: "Done" }));
    await waitFor(() => expect(screen.queryByRole("dialog")).not.toBeInTheDocument());
    await waitFor(() => expect(JSON.stringify(lastQueryClient.getMutationCache().getAll().map((x) => x.state.data))).not.toContain("ABCD-2345"));
  });

  it("homes_revoke_confirmsThenCalls", async () => {
    m.syncRevokeHome.mockResolvedValue(undefined);
    renderWith(<Homes />);
    await screen.findByText("Prizren store");
    fireEvent.click(screen.getByRole("button", { name: "Revoke" }));
    expect(await screen.findByText(/Revoke Prizren store\?/)).toBeInTheDocument();
    expect(m.syncRevokeHome).not.toHaveBeenCalled();
    fireEvent.click(within(screen.getByRole("dialog")).getByRole("button", { name: "Revoke" }));
    await waitFor(() => expect(m.syncRevokeHome).toHaveBeenCalledWith(COMPANY, HOME.id));
  });

  it("revoked homes are muted with a chip and no actions", async () => {
    m.syncHomes.mockResolvedValue({ ...homesFixture, items: [{ ...HOME, revokedAt: "2026-12-09T09:00:00+00:00" }] });
    renderWith(<Homes />);
    await screen.findByText("Prizren store");
    expect(screen.getByText("Revoked")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Revoke" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "New pairing code" })).not.toBeInTheDocument();
  });
});

describe("HomeDetail", () => {
  it("homes_detail_preselectsCurrentAssignment", async () => {
    m.syncWarehouseHomes.mockResolvedValue(warehouseHomesFixture);
    renderWith(<HomeDetail />, `/sync/homes/${HOME.id}`);
    const trigger = await screen.findByRole("combobox", { name: "Home for Main shop" });
    await waitFor(() => expect(trigger).toHaveTextContent("This home"));
    expect(screen.getByRole("combobox", { name: "Home for Depot" })).toHaveTextContent("Cloud");
  });

  it("homes_assignWarehouseHome", async () => {
    m.syncWarehouseHome.mockResolvedValue(undefined);
    renderWith(<HomeDetail />, `/sync/homes/${HOME.id}`);
    const trigger = await screen.findByRole("combobox", { name: "Home for Main shop" });
    await chooseOption(trigger, "This home");
    m.syncWarehouseHomes.mockResolvedValue(warehouseHomesFixture);
    await waitFor(() => expect(m.syncWarehouseHome).toHaveBeenCalledWith(COMPANY, WH1, { homeId: HOME.id }));
    await waitFor(() => expect(screen.getByRole("combobox", { name: "Home for Main shop" })).toHaveTextContent("This home"));
    await chooseOption(screen.getByRole("combobox", { name: "Home for Main shop" }), "Cloud");
    await waitFor(() => expect(m.syncWarehouseHome).toHaveBeenLastCalledWith(COMPANY, WH1, { homeId: undefined }));
  });

  it("shows the backend's localized conflict title when assignment is refused", async () => {
    m.syncWarehouseHome.mockRejectedValue(
      new ApiException("c", 409, JSON.stringify({ title: "This warehouse already has stock in the cloud.", status: 409, code: "WarehouseHasCloudStock" }), {}, null),
    );
    renderWith(<HomeDetail />, `/sync/homes/${HOME.id}`);
    await chooseOption(await screen.findByRole("combobox", { name: "Home for Depot" }), "This home");
    expect(await screen.findByText("This warehouse already has stock in the cloud.")).toBeInTheDocument();
  });

  it("homes_settings_validatesRange", async () => {
    m.syncHomeSettings.mockResolvedValue({ ...HOME, offlineAfterHours: 48 });
    renderWith(<HomeDetail />, `/sync/homes/${HOME.id}`);
    const input = await screen.findByLabelText("Offline after (hours)");
    const save = screen.getByRole("button", { name: "Save" });
    for (const bad of ["0", "169", "", "1.5"]) {
      fireEvent.change(input, { target: { value: bad } });
      expect(save).toBeDisabled();
    }
    expect(screen.getByText("Enter a whole number of hours from 1 to 168.")).toBeInTheDocument();
    fireEvent.change(input, { target: { value: "48" } });
    expect(save).toBeEnabled();
    await act(async () => fireEvent.click(save));
    await waitFor(() => expect(m.syncHomeSettings).toHaveBeenCalledWith(COMPANY, HOME.id, { offlineAfterHours: 48 }));
  });
});
