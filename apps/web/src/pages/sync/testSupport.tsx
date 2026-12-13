import { QueryClient, QueryClientProvider } from "@tanstack/react-query";
import { render, type RenderResult } from "@testing-library/react";
import { ApiException } from "@pako/shared";
import type { ReactNode } from "react";
import { MemoryRouter } from "react-router-dom";

import { ConfirmProvider } from "@/components/ui/confirm-dialog";
import { IntlProviderWrapper } from "@/i18n/IntlProviderWrapper";

export const COMPANY = "11111111-1111-1111-1111-111111111111";

export function renderPage(children: ReactNode, entry = "/"): RenderResult {
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  return render(
    <MemoryRouter initialEntries={[entry]}>
      <IntlProviderWrapper>
        <QueryClientProvider client={queryClient}>
          <ConfirmProvider>{children}</ConfirmProvider>
        </QueryClientProvider>
      </IntlProviderWrapper>
    </MemoryRouter>,
  );
}

export const problem = (status: number, title: string, code = "X") =>
  new ApiException(title, status, JSON.stringify({ title, status, code }), {}, null);
