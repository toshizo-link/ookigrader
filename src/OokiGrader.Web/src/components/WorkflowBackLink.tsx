import { Link, useLocation, useNavigate } from "../router";
import { Icon } from "./Icon";

function destinationLabel(href: string) {
  const url = new URL(href, window.location.origin);
  if (url.origin !== window.location.origin) return;
  const path = url.pathname;
  if (path === "/review") {
    if (url.searchParams.has("questionId")) return "この問題の答案へ戻る";
    if (url.searchParams.get("tab") === "grading") return "問題一覧へ戻る";
    if (url.searchParams.get("tab") === "name") return "氏名確認へ戻る";
    return url.searchParams.has("group") ? "答案一覧へ戻る" : "答案一覧・確認へ戻る";
  }
  if (path === "/reports") return "採点結果一覧へ戻る";
  if (/^\/results\/[^/]+$/.test(path)) return "採点結果へ戻る";
  if (/^\/students\/[^/]+$/.test(path)) return "生徒の詳細へ戻る";
  if (path === "/sessions" || /^\/sessions\/[^/]+$/.test(path)) return "答案受付へ戻る";
  if (path === "/") return "ホームへ戻る";
}

export function useWorkflowReturn(fallbackHref: string) {
  const location = useLocation();
  const navigate = useNavigate();
  const current = location.pathname + location.search + location.hash;
  const previous = location.previousHref;
  const previousPath = previous?.startsWith("/") && !/^\/[/\\]/.test(previous) ? new URL(previous, window.location.origin) : undefined;
  const params = new URLSearchParams(location.search);
  const sameDetail = location.pathname === "/review" && previousPath?.pathname === "/review" &&
    ["questionId", "group", "submission"].some(key => params.has(key) && params.get(key) === previousPath.searchParams.get(key));
  const followsPrevious = previous && previousPath && previous !== current && !sameDetail && destinationLabel(previous);
  // A normal link opened in a new tab has no SPA history entry of its own.
  const opener = !previous && document.referrer ? new URL(document.referrer) : undefined;
  const openerHref = opener?.origin === window.location.origin ? opener.pathname + opener.search + opener.hash : undefined;
  const href = followsPrevious ? previous
    : openerHref && openerHref !== current && destinationLabel(openerHref) ? openerHref : fallbackHref;
  function goBack() {
    if (followsPrevious) window.history.back();
    else navigate(href, { replace: true });
  }
  return { href, label: destinationLabel(href), goBack };
}

export function WorkflowBackLink({ fallbackHref, className = "back-link" }: { fallbackHref: string; className?: string }) {
  const back = useWorkflowReturn(fallbackHref);
  return <Link to={back.href} className={className} onClick={event => {
    if (event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    back.goBack();
  }}><Icon name="arrowLeft" size={17} /> {back.label}</Link>;
}
