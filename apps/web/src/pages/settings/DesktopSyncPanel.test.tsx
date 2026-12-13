import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor, within } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { ConfirmProvider } from "@/components/ui/confirm-dialog";
import { IntlProviderWrapper } from "@/i18n/IntlProviderWrapper";
import statusFixture from "@/mocks/sync-desktop-status.json";
import { DesktopSyncPanel } from "@/pages/settings/DesktopSyncPanel";
import { TillSyncStatus } from "@/pages/pos/TillSyncStatus";

const LOCAL = "22222222-2222-4222-8222-222222222222";
const OTHER = "33333333-3333-4333-8333-333333333333";

const access = vi.hoisted(() => ({ isAdmin: true }));
const api = vi.hoisted(() => ({ desktopSyncStatus: vi.fn(), desktopSyncRebase: vi.fn() }));

vi.mock("@/api/client", async () => {
  const actual = await vi.importActual<typeof import("@/api/client")>("@/api/client");
  return { ...actual, apiClient: { ...actual.apiClient, ...api } };
});

vi.mock("@/context/CompanyContext", () => ({
  useCompany: () => ({
    activeCompanyId: LOCAL,
    activeCompany: { id: LOCAL, name: "Firma A" },
    companies: [
      { id: LOCAL, name: "Firma A" },
      { id: OTHER, name: "Firma B" },
    ],
  }),
}));

vi.mock("@/hooks/useMyAccess", () => ({
  useMyAccess: () => ({ access: { isAdmin: access.isAdmin }, isLoading: false, canSee: () => true, canWrite: () => true, canApprove: () => true }),
}));

const bridge = {
  isDesktop: true,
  version: "1.0.0",
  backupNow: vi.fn(),
  listBackups: vi.fn(),
  restoreFromFile: vi.fn(),
  chooseBackupDir: vi.fn(),
  getBackupSettings: vi.fn(),
  openLogFolder: vi.fn(),
  syncPair: vi.fn(),
  syncUnpair: vi.fn(),
  syncStatus: vi.fn(),
};

const PAIRED = {
  paired: true as const,
  homeId: statusFixture.homeId,
  cloudUrl: "https://app.pako.example/",
  cloudCompanyId: OTHER,
  localCompanyId: LOCAL,
};

function renderUi(ui = <DesktopSyncPanel />) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <QueryClientProvider client={queryClient}>
      <IntlProviderWrapper>
        <ConfirmProvider>{ui}</ConfirmProvider>
      </IntlProviderWrapper>
    </QueryClientProvider>,
  );
}

function ago(ms: number) {
  return new Date(Date.now() - ms).toISOString();
}

beforeEach(() => {
  access.isAdmin = true;
  Object.values(bridge).forEach((v) => typeof v === "function" && "mockReset" in v && v.mockReset());
  bridge.syncStatus.mockResolvedValue({ paired: false });
  api.desktopSyncStatus.mockReset();
  api.desktopSyncRebase.mockReset();
  api.desktopSyncStatus.mockResolvedValue({ ...statusFixture, lastError: undefined, oldestUnsentAt: ago(5 * 60_000), lastAckAt: ago(60_000) });
  (window as unknown as { pakoDesktop?: unknown }).pakoDesktop = bridge;
});

afterEach(() => {
  delete (window as unknown as { pakoDesktop?: unknown }).pakoDesktop;
});

async function fillPair(code = "ABCD2345", url = "https://app.pako.example") {
  fireEvent.change(await screen.findByLabelText("Cloud address"), { target: { value: url } });
  fireEvent.change(screen.getByLabelText("Pairing code"), { target: { value: code } });
}

describe("DesktopSyncPanel", () => {
  it("desktopSync_pairForm_callsIpc", async () => {
    bridge.syncPair.mockResolvedValue({ ok: true, status: PAIRED });
    renderUi();
    await fillPair();
    fireEvent.click(screen.getByRole("button", { name: "Pair" }));
    await waitFor(() => expect(bridge.syncPair).toHaveBeenCalledWith("https://app.pako.example", "ABCD2345", LOCAL));
  });

  it("desktopSync_pairForm_offersOnlyActiveCompany", async () => {
    bridge.syncPair.mockResolvedValue({ ok: true, status: PAIRED });
    renderUi();
    await fillPair();
    const picker = screen.getByLabelText("Company on this PC");
    expect(picker).toHaveTextContent("Firma A");
    expect(screen.getByText("To pair another company, switch to it first.")).toBeInTheDocument();
    fireEvent.click(picker);
    expect(screen.queryByRole("option", { name: "Firma B" })).not.toBeInTheDocument();
    fireEvent.click(screen.getByRole("button", { name: "Pair" }));
    await waitFor(() => expect(bridge.syncPair).toHaveBeenCalledWith("https://app.pako.example", "ABCD2345", LOCAL));
  });

  it("desktopSync_pairForm_normalisesCode", async () => {
    bridge.syncPair.mockResolvedValue({ ok: true, status: PAIRED });
    renderUi();
    await fillPair("ab-cd 2o4l");
    fireEvent.click(screen.getByRole("button", { name: "Pair" }));
    await waitFor(() => expect(bridge.syncPair).toHaveBeenCalledWith("https://app.pako.example", "ABCD2041", LOCAL));
  });

  it("desktopSync_pairForm_rejectsHttpCloudUrl", async () => {
    renderUi();
    await fillPair("ABCD2345", "http://app.pako.example");
    expect(screen.getByText("Use a secure address (https).")).toBeInTheDocument();
    expect(screen.getByRole("button", { name: "Pair" })).toBeDisabled();
    fireEvent.change(screen.getByLabelText("Cloud address"), { target: { value: "http://localhost:5248" } });
    expect(screen.getByRole("button", { name: "Pair" })).toBeEnabled();
    expect(bridge.syncPair).not.toHaveBeenCalled();
  });

  it("desktopSync_pairForm_showsFriendlyAndRawErrors", async () => {
    bridge.syncPair.mockResolvedValueOnce({ ok: false, error: "Too many pairing attempts. Wait a minute and try again." });
    renderUi();
    await fillPair();
    fireEvent.click(screen.getByRole("button", { name: "Pair" }));
    expect(await screen.findByText("Too many pairing attempts. Wait a minute and try again.")).toBeInTheDocument();
    fireEvent.change(screen.getByLabelText("Pairing code"), { target: { value: "ABCD2345" } });
    bridge.syncPair.mockResolvedValueOnce({ ok: false, error: "The cloud refused the pairing (HTTP 400)." });
    fireEvent.click(screen.getByRole("button", { name: "Pair" }));
    expect(await screen.findByText("The cloud refused the pairing (HTTP 400).")).toBeInTheDocument();
  });

  it("desktopSync_codeNotRetained", async () => {
    bridge.syncPair.mockResolvedValue({ ok: true, status: PAIRED });
    renderUi();
    await fillPair();
    fireEvent.click(screen.getByRole("button", { name: "Pair" }));
    await waitFor(() => expect(bridge.syncPair).toHaveBeenCalled());
    bridge.syncStatus.mockResolvedValue(PAIRED);
    await waitFor(() => expect(screen.queryByLabelText("Pairing code")).not.toBeInTheDocument());
    expect(document.body.innerHTML).not.toContain("ABCD2345");
  });

  it("desktopSync_statusShowsUnsentAndLastAck", async () => {
    bridge.syncStatus.mockResolvedValue(PAIRED);
    renderUi();
    expect(await screen.findByText("Paired")).toBeInTheDocument();
    expect(screen.getByText("app.pako.example")).toBeInTheDocument();
    expect(await screen.findByText(/3 events/)).toBeInTheDocument();
    expect(screen.getByText(/oldest 5 min/)).toBeInTheDocument();
    expect(screen.getByText("Last acknowledged")).toBeInTheDocument();
    expect(screen.getByText(statusFixture.epochId)).toBeInTheDocument();
  });

  it("desktopSync_statusShowsUnhomedMovesCount", async () => {
    bridge.syncStatus.mockResolvedValue(PAIRED);
    api.desktopSyncStatus.mockResolvedValue({ ...statusFixture, movesInUnhomedWarehouses: 7, heldMasterRows: 2, oldestUnsentAt: undefined });
    renderUi();
    const row = (await screen.findByText("Moves in warehouses without a home")).closest("div") as HTMLElement;
    expect(within(row.parentElement as HTMLElement).getByText("7")).toBeInTheDocument();
    expect(screen.getByText(/Assign homes in the cloud/)).toBeInTheDocument();
    expect(screen.getByText("Master rows held")).toBeInTheDocument();
  });

  it("desktopSync_overOneHour_usesWarningToken", async () => {
    bridge.syncStatus.mockResolvedValue(PAIRED);
    api.desktopSyncStatus.mockResolvedValue({ ...statusFixture, oldestUnsentAt: ago(2 * 3_600_000) });
    renderUi();
    expect((await screen.findByText(/oldest 2 h 0 min/)).className).toContain("text-warning-foreground");
  });

  it("desktopSync_unpairConfirms", async () => {
    bridge.syncStatus.mockResolvedValue(PAIRED);
    bridge.syncUnpair.mockResolvedValue({ ok: true, status: { paired: false } });
    renderUi();
    fireEvent.click(await screen.findByRole("button", { name: "Unpair" }));
    expect(bridge.syncUnpair).not.toHaveBeenCalled();
    const dialog = await screen.findByRole("dialog");
    fireEvent.click(within(dialog).getByRole("button", { name: "Confirm" }));
    await waitFor(() => expect(bridge.syncUnpair).toHaveBeenCalledTimes(1));
  });

  it("desktopSync_resync_confirmsThenCalls", async () => {
    bridge.syncStatus.mockResolvedValue(PAIRED);
    api.desktopSyncRebase.mockResolvedValue(undefined);
    renderUi();
    fireEvent.click(await screen.findByRole("button", { name: "Resync" }));
    expect(api.desktopSyncRebase).not.toHaveBeenCalled();
    const dialog = await screen.findByRole("dialog");
    expect(within(dialog).getByText(/Resend the full stock state/)).toBeInTheDocument();
    fireEvent.click(within(dialog).getByRole("button", { name: "Confirm" }));
    await waitFor(() => expect(api.desktopSyncRebase).toHaveBeenCalledTimes(1));
    expect(await screen.findByText(/Resync started/)).toBeInTheDocument();
  });

  it("desktopSync_nonAdmin_cannotPairOrUnpair", async () => {
    access.isAdmin = false;
    renderUi();
    expect(await screen.findByText("Only an administrator can pair or unpair this PC.")).toBeInTheDocument();
    expect(screen.queryByLabelText("Pairing code")).not.toBeInTheDocument();
    bridge.syncStatus.mockResolvedValue(PAIRED);
    renderUi();
    await screen.findAllByText("Paired");
    expect(screen.queryByRole("button", { name: "Unpair" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Resync" })).not.toBeInTheDocument();
  });

  it("browser_noBridge_sectionHidden", async () => {
    delete (window as unknown as { pakoDesktop?: unknown }).pakoDesktop;
    const { container } = renderUi();
    await new Promise((r) => setTimeout(r, 20));
    expect(container).toBeEmptyDOMElement();
    expect(api.desktopSyncStatus).not.toHaveBeenCalled();
  });
});

describe("TillSyncStatus", () => {
  it("till_unsentOverOneHour_warning", async () => {
    api.desktopSyncStatus.mockResolvedValue({ ...statusFixture, unsent: 4, oldestUnsentAt: ago(90 * 60_000) });
    renderUi(<TillSyncStatus />);
    const el = await screen.findByText(/4 unsent events/);
    expect(el.className).toContain("text-warning-foreground");
  });

  it("till_unsentUnderOneHour_noWarning", async () => {
    api.desktopSyncStatus.mockResolvedValue({ ...statusFixture, unsent: 4, oldestUnsentAt: ago(10 * 60_000) });
    renderUi(<TillSyncStatus />);
    const el = await screen.findByText(/4 unsent events/);
    expect(el.className).not.toContain("text-warning-foreground");
  });

  it("till_notPairedOrBrowser_hidden", async () => {
    api.desktopSyncStatus.mockResolvedValue({ ...statusFixture, paired: false, unsent: 0 });
    const first = renderUi(<TillSyncStatus />);
    await waitFor(() => expect(api.desktopSyncStatus).toHaveBeenCalled());
    expect(first.container).toBeEmptyDOMElement();
    first.unmount();
    delete (window as unknown as { pakoDesktop?: unknown }).pakoDesktop;
    const second = renderUi(<TillSyncStatus />);
    expect(second.container).toBeEmptyDOMElement();
  });
});
