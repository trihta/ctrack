import { useQuery } from "@tanstack/react-query";
import { Link } from "react-router";
import { api, type Me } from "../api";
import { PageHead } from "../panel";
import { DeleteForm, ResetForm, ResetSection } from "../ResetData";
import { ProfileSignIn } from "../ProfileSignIn";
import { Section, useDefaults } from "../ui";
import { t, tx } from "../t";

export function Profile() {
  const me = useQuery({ queryKey: ["me"], queryFn: () => api.get<Me>("/api/me") });
  const prefs = useDefaults();
  return (
    <main className="page profile">
      <PageHead title={t("Profile")} />
      <ProfileSignIn reset={{ section: (open) => <ResetSection open={open} />, form: (what, close) => (what === "reset" ? <ResetForm close={close} /> : <DeleteForm close={close} />) }} before={
      <Section title={t("You")}>
        <div className="list">
          <div><span className="muted">{t("Name")}</span><b>{me.data?.name || "—"}</b></div>
          <div><span className="muted">{t("Email")}</span><b>{me.data?.email}</b></div>
        </div>
        <p className="muted">{t("With Google, Microsoft or another provider, your name and email come from there. Change them there.")}</p>
      </Section>
      }>
      <Section title={t("On your phone")}>
        <p className="muted">{t("Install {app} like an app: open this site in Chrome, then menu › Add to Home screen › Install (iPhone: Safari, Share › Add to Home Screen). It gets its own icon and the whole screen, and on Android other apps can share photos and PDFs with it.")}</p>
      </Section>
      <Section title={t("Export your data")}>
        <p className="muted">{t("Downloads a ZIP file with everything you own or recorded: accounts and entries, planned costs, assets, stock, contacts, lists, receipts and receipt photos. Each list is a table (CSV) for Excel or similar, and all of it is also in one JSON file. What other people only share with you is not included.")}</p>
        <div className="row"><a className="btn" href={`/api/export?decimalComma=${(1.5).toLocaleString(prefs.locale ?? undefined).includes(",")}`} download>{t("Export data")}</a></div>
        <p className="muted small">{t("The file is not encrypted. Keep it in a safe place.")}</p>
      </Section>
      <p className="muted">{tx("Default settings, lists and the agents for receipts and backups are under {0}.", <Link to="/settings/defaults">{t("Settings")}</Link>)}</p>
      </ProfileSignIn>
    </main>
  );
}
