import { Component, type ReactNode } from "react";
import { t } from "./t";

/** Instead of a white page: a part that could not be loaded or shown. Often a new version is out and this tab still has the old one. */
export class Boundary extends Component<{ children: ReactNode }, { failed: boolean }> {
  state = { failed: false };
  static getDerivedStateFromError() { return { failed: true }; }
  render() {
    if (!this.state.failed) return this.props.children;
    return (
      <div className="stack" role="alert">
        <p className="error">{t("This content could not be displayed. A new version of {app} may be available. Save your input, then reload the page.")}</p>
        <div className="row"><button type="button" onClick={() => window.location.reload()}>{t("Reload")}</button></div>
      </div>
    );
  }
}
