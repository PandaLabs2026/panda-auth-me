import { useEffect, useState } from "react"
import { fetchWithTimeout } from "@/lib/fetch-with-timeout"
import { useI18n } from "@/lib/i18n"
import { HOSTED_MFA, HOSTED_TICKET_HEADER } from "@/lib/mfa-api"
import SecurityPage from "@/pages/security"

type Binding = { subject: string; publicAccounts: boolean; location: string }

export default function HostedSecurityPage() {
  const { t } = useI18n()
  const [ticket] = useState(() => new URLSearchParams(window.location.hash.slice(1)).get("ticket"))
  const [session, setSession] = useState<Binding | null>(null)
  const [failed, setFailed] = useState(!ticket)

  useEffect(() => {
    const hostedBase = ["/public/me/", "/public/me/hosted-security/"].includes(import.meta.env.BASE_URL)
    if (!ticket || !/^[A-Za-z0-9_-]{1,2048}$/.test(ticket) || !hostedBase) {
      setFailed(true)
      return
    }
    // Retain the opaque pass only in this page's memory.
    window.history.replaceState(window.history.state, "", window.location.pathname)
    const controller = new AbortController()
    void fetchWithTimeout(HOSTED_MFA + "/session", {
      cache: "no-store", signal: controller.signal, headers: { [HOSTED_TICKET_HEADER]: ticket },
    }, async response => {
      if (!response.ok) throw new Error()
      const result = await response.json() as Binding
      if (!result.subject || new URL(result.location).protocol !== "https:") throw new Error()
      if (!controller.signal.aborted) setSession(result)
    }).catch(() => { if (!controller.signal.aborted) setFailed(true) })
    return () => controller.abort()
  }, [ticket])

  if (failed) return <p role="alert">{t("安全设置会话已失效。请返回原账户中心并重新打开。")}</p>
  if (!session || !ticket) return <p role="status">{t("加载中…")}</p>
  return <main className="mx-auto w-full max-w-3xl p-6"><SecurityPage hosted={{ ...session, ticket }} /></main>
}
