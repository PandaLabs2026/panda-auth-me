import { act, screen, waitFor } from "@testing-library/react"
import userEvent from "@testing-library/user-event"
import { expect, it, vi } from "vitest"
import { createRoot } from "react-dom/client"

vi.mock("react-dom/client", { spy: true })

it("opens both credential forms from the standalone hosted security entry", async () => {
  const user = userEvent.setup()
  const root = document.createElement("div")
  root.id = "root"
  document.body.append(root)
  const previous = location.href
  vi.stubEnv("BASE_URL", "/public/me/hosted-security/")
  history.replaceState(null, "", "/public/me/hosted-security/#ticket=fixture")
  const fetch = vi.fn(async (url: string, _init?: RequestInit) => {
    if (url.endsWith("/session")) return Response.json({
      subject: "fixture", publicAccounts: true, location: "https://account.example.invalid/me/security",
    })
    if (url.endsWith("/status")) return Response.json({
      totpAvailable: false, hasActiveFactor: false, requiresReconfiguration: false, recoveryCodeCount: 0,
    })
    return Response.json([])
  })
  vi.stubGlobal("fetch", fetch)
  try {
    await act(async () => { await import("./hosted-security") })
    for (const [name, field] of [["修改密码", "新密码"], ["更换登录邮箱", "新登录邮箱"]]) {
      const trigger = await screen.findByRole("button", { name })
      await user.click(trigger)
      expect(await screen.findByLabelText(field)).toBeVisible()
      await user.click(screen.getByRole("button", { name: "取消" }))
      await waitFor(() => expect(trigger).toHaveFocus())
    }
    expect(location.hash).toBe("")
    expect(location.pathname).toBe("/public/me/hosted-security/")
    for (const [url, init] of fetch.mock.calls) {
      expect(url).toMatch(/^\/account\/security\/mfa\/user\/(session|status|factors)$/)
      expect(init?.method ?? "GET").toBe("GET")
      expect(new Headers(init?.headers).get("X-Panda-Security-Handoff")).toBe("fixture")
    }
  } finally {
    act(() => vi.mocked(createRoot).mock.results[0]?.value?.unmount())
    root.remove()
    history.replaceState(null, "", previous)
    vi.unstubAllEnvs()
    vi.unstubAllGlobals()
  }
})
