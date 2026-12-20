import { createMemoryRouter, RouterProvider } from "react-router"
import { StrictMode } from "react"
import { createRoot } from "react-dom/client"
import { QueryClient, QueryClientProvider } from "@tanstack/react-query"
import ErrorBoundary from "@/components/patterns/ErrorBoundary"
import { I18nProvider } from "@/lib/i18n"
import { i18nConfig } from "@/i18n/config"
import HostedSecurityPage from "@/pages/hosted-security"
import "./style.css"

const queries = new QueryClient({
  defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } },
})

const router = createMemoryRouter([{ path: "/", element: <HostedSecurityPage /> }])
createRoot(document.getElementById("root")!).render(
  <StrictMode>
    <ErrorBoundary>
      <QueryClientProvider client={queries}>
        <I18nProvider config={i18nConfig}>
          <RouterProvider router={router} />
        </I18nProvider>
      </QueryClientProvider>
    </ErrorBoundary>
  </StrictMode>,
)
