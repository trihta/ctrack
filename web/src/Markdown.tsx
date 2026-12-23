import ReactMarkdown from "react-markdown";
import remarkGfm from "remark-gfm";

/**
 * A page's text as it is meant to look. HTML in it is shown as text, never run. Pictures from other servers are not loaded: they would
 * tell that server who reads the page, so they become links.
 */
export default function Markdown({ text }: { text: string }) {
  return (
    <div className="markdown">
      <ReactMarkdown remarkPlugins={[remarkGfm]} components={{
        a: ({ href, children }) => <a href={href} target="_blank" rel="noopener noreferrer">{children}</a>,
        img: ({ src, alt }) => <a href={typeof src === "string" ? src : undefined} target="_blank" rel="noopener noreferrer">{alt || "Picture"}</a>,
      }}>{text}</ReactMarkdown>
    </div>
  );
}
