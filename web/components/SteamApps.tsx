"use client";

import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { PublishButton } from "@/components/Publish";
import { request } from "@/lib/client";
import { useDescribeError } from "@/lib/i18n";
import type { SteamLink } from "@/lib/types";

/** Lo enlazado con Steam (#233): buscar IDs, poner el .exe de cada juego de una colección, quitar y publicar solo esto. */
export function SteamApps() {
  const t = useTranslations("steamApps");
  const describe = useDescribeError();
  const cache = useQueryClient();
  // Mientras está abierta se vuelve a pedir: la búsqueda corre como tarea y va agregando.
  const links = useQuery({ queryKey: ["steam"], queryFn: () => request<SteamLink[]>("/api/steam"), refetchInterval: 5000 });
  const [ids, setIds] = useState("");
  const wanted = ids.split(/\D+/).filter(Boolean).map(Number);
  const find = useMutation({ mutationFn: () => request<number>("/api/steam", { method: "POST", body: JSON.stringify({ ids: wanted }) }), onSuccess: () => setIds("") });
  const change = useMutation({
    mutationFn: ({ link, run }: { link: SteamLink; run?: string }) =>
      request<void>(`/api/steam/${link.appId}/${link.versionId}`, run === undefined ? { method: "DELETE" } : { method: "PUT", body: JSON.stringify({ run }) }),
    onSuccess: () => cache.invalidateQueries({ queryKey: ["steam"] }),
  });
  const error = find.error ?? change.error ?? links.error;

  return (
    <section className="panel">
      <h2>{t("title")}</h2>
      <p className="small muted">{t("help")}</p>
      <form className="sentence" onSubmit={(e) => { e.preventDefault(); find.mutate(); }}>
        <input className="ot-input" aria-label={t("ids")} placeholder={t("ids")} value={ids} onChange={(e) => setIds(e.target.value)} />
        <button className="ot-btn" type="submit" disabled={wanted.length === 0 || find.isPending}>{t("find")}</button>
        <PublishButton kind="steam" id={0} />
      </form>
      {find.isSuccess && <p className="small" role="status">{t("queued")}</p>}
      {error && <p className="error small" role="alert">{describe(error)}</p>}
      {links.data?.length === 0 && <p className="small muted">{t("empty")}</p>}
      <ul className="publish-files">
        {links.data?.map((l) => (
          <li key={`${l.appId}-${l.versionId}`}>
            <form className="sentence" onSubmit={(e) => { e.preventDefault(); change.mutate({ link: l, run: String(new FormData(e.currentTarget).get("run")) }); }}>
              <code className="small">{l.appId}</code>
              <span style={{ flex: 1 }}>{l.game} <span className="small muted">{l.platform}</span></span>
              <input className="ot-input" name="run" key={l.run} defaultValue={l.run ?? ""} placeholder=".exe" aria-label={t("run", { game: l.game })} />
              <button className="ot-btn" type="submit">{t("save")}</button>
              <button className="ot-btn ot-btn-ghost" type="button" onClick={() => change.mutate({ link: l })}>{t("remove")}</button>
            </form>
          </li>
        ))}
      </ul>
    </section>
  );
}
