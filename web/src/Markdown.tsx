import ReactMarkdown from "react-markdown";
import remarkGfm from "remark-gfm";
import { whyPlain } from "./plainText";
import { t } from "./t";

/**
 * A page's text as it is meant to look. HTML in it is shown as text, never run. Pictures from other servers are not loaded: they would
 * tell that server who reads the page, so they become links.
 * A text that is too long or too deeply nested is shown as it was written.
 */
export default function Markdown({ text }: { text: string }) {
  const plain = whyPlain(text);
  if (plain) return <div className="preview"><p className="muted small">{plain}</p><pre>{text}</pre></div>;
  return (
    <div className="markdown">
      <ReactMarkdown remarkPlugins={[remarkGfm]} components={{
        a: ({ href, children }) => <a href={href} target="_blank" rel="noopener noreferrer">{children}</a>,
        img: ({ src, alt }) => <a href={typeof src === "string" ? src : undefined} target="_blank" rel="noopener noreferrer">{alt || t("Picture")}</a>,
      }}>{text}</ReactMarkdown>
    </div>
  );
}
