"use client";

import { useMutation, useQuery } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { PublishButton } from "@/components/Publish";
import { request } from "@/lib/client";
import { useDescribeError } from "@/lib/i18n";

/** Lo enlazado con Steam (#233, #235): cuánto hay, actualizarlo desde IGDB (y pedir ids que falten) y publicar solo esto. */
export function SteamApps() {
  const t = useTranslations("steamApps");
  const describe = useDescribeError();
  // Mientras está abierta se vuelve a pedir: la actualización corre como tarea y va agregando.
  const count = useQuery({ queryKey: ["steam"], queryFn: () => request<number>("/api/steam"), refetchInterval: 5000 });
  const [ids, setIds] = useState("");
  const find = useMutation({
    mutationFn: () => request<number>("/api/steam", { method: "POST", body: JSON.stringify({ ids: ids.split(/\D+/).filter(Boolean).map(Number) }) }),
    onSuccess: () => setIds(""),
  });
  const error = find.error ?? count.error;

  return (
    <section className="panel">
      <h2>{t("title")}</h2>
      <p className="small muted">{t("help")}</p>
      {count.data != null && <p className="small">{t("count", { count: count.data })}</p>}
      <form className="sentence" onSubmit={(e) => { e.preventDefault(); find.mutate(); }}>
        <input className="ot-input" aria-label={t("ids")} placeholder={t("ids")} value={ids} onChange={(e) => setIds(e.target.value)} />
        <button className="ot-btn" type="submit" disabled={find.isPending}>{t("find")}</button>
        <PublishButton kind="steam" id={0} />
      </form>
      {find.isSuccess && <p className="small" role="status">{t("queued")}</p>}
      {error && <p className="error small" role="alert">{describe(error)}</p>}
    </section>
  );
}
