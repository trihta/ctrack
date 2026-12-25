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
        <p className="muted">{t("If you sign in with Google, Microsoft or another provider, your name and email address are managed by that provider.")}</p>
      </Section>
      }>
      <Section title={t("Installation on a phone")}>
        <p className="muted">{t("Install {app} on your phone: open this site in Chrome and select menu › Add to Home screen › Install (iPhone: Safari, Share › Add to Home Screen). {app} then opens in full screen from its own icon. On Android, you can also share photos and PDFs with it from other apps.")}</p>
      </Section>
      <Section title={t("Export your data")}>
        <p className="muted">{t("Downloads a ZIP file with all data you own or have recorded: accounts and entries, planned costs, assets, stock, contacts, lists, receipts and receipt photos. Each list is included as a CSV table for Excel and similar programs, and the complete data as a JSON file. Records that other people share with you are not included.")}</p>
        <div className="row"><a className="btn" href={`/api/export?decimalComma=${(1.5).toLocaleString(prefs.locale ?? undefined).includes(",")}`} download>{t("Export data")}</a></div>
        <p className="muted small">{t("The file is not encrypted. Store it in a secure location.")}</p>
      </Section>
      <p className="muted">{tx("Default settings, lists and the agents for receipts and backups are under {0}.", <Link to="/settings/defaults">{t("Settings")}</Link>)}</p>
      </ProfileSignIn>
    </main>
  );
}
