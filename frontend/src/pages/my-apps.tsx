import { useQuery } from "@tanstack/react-query"
import { Button } from "@/components/ui/button"
import { handleUnauthorized, useSession } from "@/lib/auth"
import { fetchWithTimeout } from "@/lib/fetch-with-timeout"
import { useI18n } from "@/lib/i18n"

type CatalogueApp = { id: string; name: string; url: string | null; status: "unknown" }

function isCatalogueApp(value: unknown): value is CatalogueApp {
  if (!value || typeof value !== "object") return false
  const { id, name, url, status } = value as Record<string, unknown>
  return typeof id === "string" && typeof name === "string" && status === "unknown" &&
    (url === null || (typeof url === "string" && URL.canParse(url) && new URL(url).protocol === "https:"))
}

export default function MyAppsPage() {
  const { t } = useI18n()
  const enabled = useSession().data?.catalogueEnabled === true
  const catalogue = useQuery({
    queryKey: ["my-apps"],
    enabled,
    retry: false,
    queryFn: ({ signal }) => fetchWithTimeout("/me/api/my-apps", { signal }, async (response) => {
      if (response.status === 401) handleUnauthorized()
      if (!response.ok) throw new Error("catalogue_unavailable")
      const body: unknown = await response.json()
      if (!body || typeof body !== "object" || !("apps" in body) ||
        !Array.isArray(body.apps) || !body.apps.every(isCatalogueApp)) throw new Error("catalogue_invalid")
      return body.apps
    }),
  })

  return <section className="space-y-4">
    <h1 className="text-2xl font-semibold">{t("我的应用")}</h1>
    {!enabled && <p>{t("应用目录尚未启用。")}</p>}
    {enabled && catalogue.isPending && <p role="status">{t("正在加载应用…")}</p>}
    {enabled && catalogue.isError && <div role="status">
      <p>{t("暂时无法加载应用。")}</p>
      <Button variant="outline" disabled={catalogue.isFetching} onClick={() => void catalogue.refetch()}>{t("重试")}</Button>
    </div>}
    {enabled && catalogue.data?.length === 0 && <p>{t("暂无应用。")}</p>}
    {enabled && !catalogue.isError && <ul className="grid gap-3 sm:grid-cols-2">
      {catalogue.data?.map(app => <li key={app.id} className="space-y-2 rounded-lg border p-4">
        <h2 className="font-medium">{app.name}</h2>
        <p className="text-sm text-muted-foreground">{t("开通状态未知")}</p>
        {app.url ? <Button asChild variant="outline"><a href={app.url}>{t("前往应用")}</a></Button>
          : <p className="text-sm text-muted-foreground">{t("应用入口待开放")}</p>}
      </li>)}
    </ul>}
  </section>
}
