import type { ExtensionPage } from "./extension";
import type { ShareMode } from "./useSharing";

/** Props for {@link SharingControls}. */
export interface SharingControlsProps {
  mode: ShareMode;
  starting: boolean;
  /** Whether sharing may start: a live session exists and no other window is sharing. */
  canStart: boolean;
  pages: ExtensionPage[] | null;
  selectedPage: string;
  onShareScreen: () => void;
  onChoosePage: () => void;
  onSelectPage: (id: string) => void;
  onSharePage: () => void;
  onStop: () => void;
}

/** Lets the user pick one of the open pages the browser extension can share. */
function PagePicker({ pages, selectedPage, starting, onSelectPage, onSharePage }:
  Pick<SharingControlsProps, "selectedPage" | "starting" | "onSelectPage" | "onSharePage"> & { pages: ExtensionPage[] }) {
  if (!pages.length) return <div className="page-choice"><p>No BBC tabs found. Open bbc.com or www.bbc.com, then choose again.</p></div>;
  return (
    <div className="page-choice">
      <label htmlFor="share-page">Choose an open BBC tab</label>
      <select id="share-page" value={selectedPage} onChange={event => onSelectPage(event.target.value)}>
        {pages.map(page => <option key={page.id} value={page.id}>{page.title} — {page.url}</option>)}
      </select>
      <button className="primary" disabled={starting || !selectedPage} onClick={onSharePage}>Share selected page</button>
    </div>
  );
}

/** Start sharing (a browser tab or an extension page) and Stop sharing controls. */
export function SharingControls(props: SharingControlsProps) {
  if (props.mode !== "none") {
    return <button className="stop-button wide" onClick={props.onStop}>■ Stop sharing</button>;
  }
  const disabled = !props.canStart || props.starting;
  return (
    <>
      <button className="primary wide" disabled={disabled} onClick={props.onShareScreen}>
        {props.starting ? "Starting…" : "Share a browser tab"}</button>
      <button className="secondary wide choose-page" disabled={disabled} onClick={props.onChoosePage}>
        Choose BBC page</button>
      {props.pages && <PagePicker pages={props.pages} selectedPage={props.selectedPage} starting={props.starting}
        onSelectPage={props.onSelectPage} onSharePage={props.onSharePage} />}
    </>
  );
}
