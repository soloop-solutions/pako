import { fireEvent, render, screen } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";

import { IntlProviderWrapper } from "@/i18n/IntlProviderWrapper";
import { CouponReceipt } from "@/pages/pos/CouponReceipt";
import { DoneDialog } from "@/pages/pos/Till";

const printCoupon = vi.fn();
vi.mock("@/lib/pos-print", () => ({ usePrintCoupon: () => (el: HTMLElement | null) => printCoupon(el), COUPON_PRINT_CSS: "" }));

const ORDER = {
  id: "o1", clientUuid: "u", number: "K1-000001", kind: 0, state: 0, orderedAt: "2026-10-31T09:00:00Z", operatorName: "Arta",
  total: 3, netTotal: 2.7, totalTax: 0.3, totalDiscount: 0, change: 0, registerId: "r1",
  lines: [{ id: "l1", lineNo: 1, itemId: "i1", description: "Qumesht", unit: "cope", quantity: 1, unitPrice: 3, discountAmount: 0, taxLetter: "D", gross: 3, net: 2.7, tax: 0.3, returnable: 1 }],
  payments: [{ paymentMethodId: "cash", name: "Arka", amount: 3 }],
  taxes: [
    { taxLetter: "D", taxRate: 0.08, gross: 1.08, net: 1, tax: 0.08 },
    { taxLetter: "E", taxRate: 0.18, gross: 1.18, net: 1, tax: 0.18 },
    { taxLetter: "A", taxRate: 0, gross: 0.74, net: 0.7, tax: 0.04 },
  ],
  fiscal: undefined,
} as never;
const STORE = { name: "Dyqani", location: "Prishtine" } as never;
const REGISTER = { code: "K1" } as never;
const ISSUER = { companyName: "Pako" };
const COPY = /KOPJE E KUPONIT|COUPON COPY/;

const renderReceipt = (isCopy?: boolean) =>
  render(
    <IntlProviderWrapper>
      <CouponReceipt order={ORDER} store={STORE} register={REGISTER} issuer={ISSUER} isCopy={isCopy} />
    </IntlProviderWrapper>,
  );

describe("CouponReceipt", () => {
  it("shows the copy label only when it is a copy", () => {
    const { unmount } = renderReceipt();
    expect(screen.queryByText(COPY)).toBeNull();
    unmount();
    renderReceipt(true);
    expect(screen.getByText(COPY)).toBeInTheDocument();
  });

  it("prints the total without VAT as the sum of the printed tax bases", () => {
    renderReceipt();
    expect(screen.getByTestId("coupon-total-net").textContent).toMatch(/2[.,]70/);
  });
});

describe("CouponReceipt totals", () => {
  const render2 = (order: object) =>
    render(
      <IntlProviderWrapper>
        <CouponReceipt order={order as never} store={STORE} register={REGISTER} issuer={ISSUER} />
      </IntlProviderWrapper>,
    );

  it("prints the total without tax and the subtotal before discount", () => {
    render2({ ...(ORDER as object), total: 2.7, netTotal: 2.4, totalDiscount: 0.3 });
    expect(screen.getByText("Totali pa TVSH")).toBeInTheDocument();
    expect(screen.getByTestId("coupon-total-net").textContent).toMatch(/2[.,]40/);
    expect(screen.getByText("Nëntotali")).toBeInTheDocument();
    expect(screen.getByTestId("coupon-subtotal").textContent).toMatch(/3[.,]00/);
  });

  it("omits the subtotal when there is no discount", () => {
    render2(ORDER as object);
    expect(screen.queryByTestId("coupon-subtotal")).toBeNull();
    expect(screen.getByText("Totali pa TVSH")).toBeInTheDocument();
  });
});

describe("CouponReceipt overdue", () => {
  const fiscalOrder = (overdue: boolean) =>
    ({ ...(ORDER as object), fiscal: { type: 0, couponId: 1, dailyNumber: 1, verificationNo: "V", issuedAt: "2026-10-31T09:00:00Z", qrCode: "", atkStatus: 1, overdue } }) as never;
  const renderFiscal = (overdue: boolean) =>
    render(
      <IntlProviderWrapper>
        <CouponReceipt order={fiscalOrder(overdue)} store={STORE} register={REGISTER} issuer={ISSUER} />
      </IntlProviderWrapper>,
    );

  it("shows the overdue badge when a pending coupon is past its send-by", () => {
    renderFiscal(true);
    expect(screen.getByTestId("coupon-overdue")).toBeInTheDocument();
  });

  it("hides the overdue badge when it is not overdue", () => {
    renderFiscal(false);
    expect(screen.queryByTestId("coupon-overdue")).toBeNull();
  });
});

describe("DoneDialog", () => {
  it("prints the original first and labels every later print as a copy", () => {
    const boot = { store: STORE, register: REGISTER, companyName: "Pako" } as never;
    render(
      <IntlProviderWrapper>
        <DoneDialog boot={boot} order={ORDER} onClose={() => {}} />
      </IntlProviderWrapper>,
    );
    expect(screen.queryByText(COPY)).toBeNull();
    const print = screen.getAllByRole("button").find((b) => /print|printo/i.test(b.textContent ?? ""))!;
    fireEvent.click(print);
    expect(printCoupon).toHaveBeenCalledTimes(1);
    expect(screen.getByText(COPY)).toBeInTheDocument();
  });
});
