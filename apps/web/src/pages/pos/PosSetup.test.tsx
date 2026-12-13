import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";

import { ApiException } from "@pako/shared";
import { ConfirmProvider } from "@/components/ui/confirm-dialog";
import { IntlProviderWrapper } from "@/i18n/IntlProviderWrapper";
import { AtkOnboardingPanel } from "@/pages/pos/PosSetup";

const api = vi.hoisted(() => ({
  atkVerifyRegister: vi.fn(),
  atkOnboardRegister: vi.fn(),
}));

vi.mock("@/api/client", async (importOriginal) => {
  const actual = await importOriginal<typeof import("@/api/client")>();
  return {
    ...actual,
    apiClient: {
      ...actual.apiClient,
      ...Object.fromEntries(Object.keys(api).map((k) => [k, (...args: unknown[]) => api[k as keyof typeof api](...args)])),
    },
  };
});
vi.mock("@/context/CompanyContext", () => ({ useCompany: () => ({ activeCompanyId: "c1" }) }));

const REGISTER = {
  id: "r1",
  storeId: "s1",
  storeName: "Main",
  code: "R1",
  name: "Till 1",
  profile: 0,
  fiscalMode: 1,
  fiscalPosNumber: 1,
  fiscalizationNumber: "FN-1",
  cashAccountId: "a1",
  isActive: true,
  certificateNotAfter: undefined,
  openSessionId: undefined,
};

const KEY_UNREADABLE_EN = "The fiscal service cannot read this register's signing key. Contact support before onboarding it again.";
const KEY_UNREADABLE_SQ = "Shërbimi fiskal nuk mund ta lexojë çelësin e nënshkrimit të kësaj arke. Kontaktoni mbështetjen para se ta regjistroni përsëri.";

const CONFIRM_EN = "The signing key of this till cannot be read on this PC. Replace it with a new one? Coupons already signed are kept and still sent.";
const CONFIRM_SQ = "Çelësi i nënshkrimit të kësaj arke nuk mund të lexohet në këtë kompjuter. Ta zëvendësojmë me një të ri? Kuponët e nënshkruar ruhen dhe dërgohen.";

function conflict(text: string) {
  return new ApiException("Conflict", 409, JSON.stringify(text), {}, null);
}

function renderPanel(onInstalled = vi.fn()) {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  render(
    <IntlProviderWrapper>
      <ConfirmProvider>
        <QueryClientProvider client={queryClient}>
          <AtkOnboardingPanel register={REGISTER} onCertificateInstalled={onInstalled} />
        </QueryClientProvider>
      </ConfirmProvider>
    </IntlProviderWrapper>,
  );
  return onInstalled;
}

async function reachGenerate() {
  fireEvent.click(screen.getByRole("button", { name: /Connect to ATK|Lidhu me ATK/ }));
  fireEvent.click(await screen.findByRole("button", { name: /Generate certificate|Gjenero certifikatën/ }));
}

describe("ATK onboarding of a till", () => {
  beforeEach(() => {
    localStorage.clear();
    Object.values(api).forEach((f) => f.mockReset());
    api.atkVerifyRegister.mockResolvedValue({ businessName: "Biz", verificationCode: "123" });
  });

  it("onboard_firstTime_sendsReplaceFalse", async () => {
    api.atkOnboardRegister.mockResolvedValue({});
    const onInstalled = renderPanel();
    await reachGenerate();
    await waitFor(() => expect(onInstalled).toHaveBeenCalled());
    expect(api.atkOnboardRegister).toHaveBeenCalledTimes(1);
    expect(api.atkOnboardRegister).toHaveBeenCalledWith("c1", "r1", { verificationCode: "123", businessName: "Biz", replaceUnreadableKey: false });
  });

  it("reonboard_keyUnreadable_confirmThenRetriesWithReplace", async () => {
    api.atkOnboardRegister.mockRejectedValueOnce(conflict(KEY_UNREADABLE_EN)).mockResolvedValueOnce({});
    const onInstalled = renderPanel();
    await reachGenerate();
    expect(await screen.findByText(CONFIRM_EN)).toBeInTheDocument();
    expect(api.atkOnboardRegister).toHaveBeenCalledTimes(1);
    fireEvent.click(screen.getByRole("button", { name: "Confirm" }));
    await waitFor(() => expect(onInstalled).toHaveBeenCalled());
    expect(api.atkOnboardRegister).toHaveBeenCalledTimes(2);
    expect(api.atkOnboardRegister).toHaveBeenLastCalledWith("c1", "r1", { verificationCode: "123", businessName: "Biz", replaceUnreadableKey: true });
  });

  it("reonboard_keyUnreadable_cancel_noSecondCall", async () => {
    api.atkOnboardRegister.mockRejectedValueOnce(conflict(KEY_UNREADABLE_EN));
    const onInstalled = renderPanel();
    await reachGenerate();
    await screen.findByText(CONFIRM_EN);
    fireEvent.click(screen.getByRole("button", { name: "Cancel" }));
    await waitFor(() => expect(screen.queryByText(CONFIRM_EN)).not.toBeInTheDocument());
    expect(api.atkOnboardRegister).toHaveBeenCalledTimes(1);
    expect(onInstalled).not.toHaveBeenCalled();
    expect(screen.getByRole("button", { name: "Generate certificate" })).toBeEnabled();
  });

  it("reonboard_keyUnreadable_sq_showsAlbanianConfirm", async () => {
    localStorage.setItem("pako.language", "sq");
    api.atkOnboardRegister.mockRejectedValueOnce(conflict(KEY_UNREADABLE_SQ));
    renderPanel();
    await reachGenerate();
    expect(await screen.findByText(CONFIRM_SQ)).toBeInTheDocument();
  });

  it("other 409 does not offer a key replacement", async () => {
    api.atkOnboardRegister.mockRejectedValueOnce(conflict("Onboarding is already in progress."));
    renderPanel();
    await reachGenerate();
    expect(await screen.findByText("Onboarding is already in progress.")).toBeInTheDocument();
    expect(screen.queryByText(CONFIRM_EN)).not.toBeInTheDocument();
  });
});
