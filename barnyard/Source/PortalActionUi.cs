using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace UCHLevelLibrary
{
    // UI only. PortalActions and all catalog/backup/request code remain unchanged.
    internal static class PortalActionUi
    {
        private sealed class ControlBox
        {
            internal Component Source;
            internal string Kind;
            internal UiBounds Bounds;
        }

        private static UndergroundComputer _owner;
        private static RectTransform _space, _grid, _list;
        private static PickableBuildButton _random, _revert;
        private static ActionFace _randomFace, _revertFace;
        private static bool _wasOpen, _pendingAudit, _lastPopup, _reportedLockedOverlap;
        private static PlacementLock _placement = new PlacementLock();
        private static readonly FieldInfo RestScale = typeof(PickableButton).GetField("initialScale",BindingFlags.Instance|BindingFlags.NonPublic);
        private static string _mode;
        private static float _settleUntil, _nextScan;
        private static Vector3 _lastPosition;
        private static Vector3 _lastScale;
        private static Vector2 _lastSize, _lastScreen;
        private static ActionPair _pair;
        private static float _height, _width;
        private static int _fontSize;

        internal static void Reset()
        {
            _owner=null; _space=_grid=_list=null; _random=_revert=null; _randomFace=_revertFace=null;
            _wasOpen=_pendingAudit=_lastPopup=false; _mode=null; _pair=new ActionPair(); _nextScan=0;
            _placement=new PlacementLock(); _reportedLockedOverlap=false;
        }

        internal static PickableBuildButton Create(UndergroundComputer uc, Transform parent, string label,
            out Text[] texts, out CanvasGroup group)
        {
            // Construct fresh components, not a clone of a live PickableButton. In particular,
            // never inherit its in-flight HoveredCursors, outline list or selection references.
            GameObject go=new GameObject("LevelLibrary "+label,typeof(RectTransform));
            go.layer=parent.gameObject.layer;
            RectTransform rt=(RectTransform)go.transform; rt.SetParent(parent,false);
            rt.anchorMin=rt.anchorMax=rt.pivot=new Vector2(0.5f,0.5f);
            go.AddComponent<LayoutElement>().ignoreLayout=true;
            Image frame=go.AddComponent<Image>();
            Image native=uc.difficultyDropdown.mainBox.GetComponent<Image>();
            frame.sprite=native.sprite; frame.type=native.type; frame.material=native.material;
            frame.color=native.color; frame.raycastTarget=false;
            BoxCollider2D collider=go.AddComponent<BoxCollider2D>(); collider.offset=Vector2.zero;
            PickableBuildButton button=go.AddComponent<PickableBuildButton>();
            button.PickColliders=new Collider2D[] { collider };
            button.HoveredCursors=new List<Cursor>();
            button.outlines=new List<Outline>(go.GetComponents<Outline>());
            button.scaleTarget=rt;
            button.hoveredScaleModifier=0; // Native outline/color hover, with a fixed independent hitbox.
            button.image=frame; button.additionalImages=new Image[0];
            button.highlightedImages=new Image[0]; button.highlightedTexts=new Text[0];
            button.job=(PickableBuildButton.BuildButtonJobs)(label=="Revert" ? -12002 : -12001);
            button.buildPage=PickableBuildButton.BuildScreenStates.FeaturedLevelTab;
            button.inventoryBook=uc.GetComponentInParent<InventoryBook>();
            InventoryPage page=uc.GetComponent<InventoryPage>();
            if (page!=null) button.pageNumber=page.pageNumber;
            button.HoverSoundEvent="UI_Online_HoverButton"; button.ClickSoundEvent="UI_Online_ClickButton";
            Text nativeText=uc.difficultyDropdown.mainLabel;
            GameObject caption=new GameObject("Label",typeof(RectTransform)); caption.layer=go.layer;
            RectTransform tr=(RectTransform)caption.transform; tr.SetParent(rt,false);
            tr.anchorMin=Vector2.zero; tr.anchorMax=Vector2.one;
            tr.offsetMin=new Vector2(30,0); tr.offsetMax=new Vector2(-30,0);
            Text text=caption.AddComponent<Text>();
            text.font=nativeText.font; text.fontSize=nativeText.fontSize; text.fontStyle=nativeText.fontStyle;
            text.color=nativeText.color; text.alignment=TextAnchor.MiddleCenter; text.text=label;
            text.resizeTextForBestFit=false; text.horizontalOverflow=HorizontalWrapMode.Overflow;
            text.verticalOverflow=VerticalWrapMode.Truncate; text.raycastTarget=false;
            button.buttonText=text;
            group=go.AddComponent<CanvasGroup>(); group.alpha=0;
            ActionFace face=go.AddComponent<ActionFace>();
            face.Button=button; face.Frame=frame; face.Label=text; face.Group=group;
            face.Normal=native.color; face.TextColor=nativeText.color;
            face.Colors=uc.advancedSearchBox.inputField.colors;
            button.Enable(true); // Fresh components start with native Visible=false; initialize their native lifecycle.
            collider.enabled=false;
            texts=new Text[] { text };
            return button;
        }

        internal static void Bind(UndergroundComputer uc, PickableBuildButton random, PickableBuildButton revert)
        {
            _owner=uc; _random=random; _revert=revert;
            _space=random.transform.parent as RectTransform;
            _randomFace=random.GetComponent<ActionFace>(); _revertFace=revert.GetComponent<ActionFace>();
            _grid=Find(uc.transform,"Featured GridView") as RectTransform;
            _list=Find(uc.transform,"Featured ListView") as RectTransform;
            _pendingAudit=true; _nextScan=0;
        }

        private static Transform Find(Transform root, string name)
        {
            if (root.name==name) return root;
            for(int i=0;i<root.childCount;i++) { Transform t=Find(root.GetChild(i),name); if(t!=null)return t; }
            return null;
        }

        internal static void Press(PickableBuildButton button)
        {
            ActionFace face=button.GetComponent<ActionFace>();
            if(face!=null) face.PressedUntil=Time.unscaledTime+0.12f;
            AkSoundEngine.PostEvent("UI_Online_ClickButton",button.gameObject);
        }

        internal static bool CanAccept(PickableBuildButton button)
        {
            ActionFace face=button.GetComponent<ActionFace>();
            return face!=null && face.Shown && face.Available;
        }

        internal static void CheckClosed()
        {
            if(_owner==null || _randomFace==null)return;
            InventoryBook book=_owner.GetComponentInParent<InventoryBook>();
            bool open=(book==null || (book.Visible && book.CurrentScreenpage==_owner.GetComponent<InventoryPage>()))
                && PickableBuildButton.buildMenuCurrentState==PickableBuildButton.BuildScreenStates.FeaturedLevelTab;
            if(!open) { _wasOpen=false; Show(false); }
        }

        // Native Update drives its outline using this button's own hover list. This last pass
        // also rejects stale cursor entries and applies local colors, press and disabled states.
        private sealed class ActionFace : MonoBehaviour
        {
            internal PickableBuildButton Button;
            internal Image Frame;
            internal Text Label;
            internal CanvasGroup Group;
            internal Color Normal, TextColor;
            internal ColorBlock Colors;
            internal bool Shown, Available;
            internal float PressedUntil;

            internal void Paint()
            {
                if(Button==null)return;
                Button.HoveredCursors.RemoveAll(c=>c==null || !HoverIsolation.Owns(c.hoveredPick,Button));
                bool hover=Shown && Available && Button.HoveredCursors.Count>0;
                Color tint=Time.unscaledTime<PressedUntil ? Colors.pressedColor : hover ? Colors.highlightedColor : Colors.normalColor;
                Frame.color=new Color(tint.r,tint.g,tint.b,Normal.a);
                if(!hover) Button.SetOutlineColor(Color.clear);
                Label.color=TextColor;
                Group.alpha=Shown ? (Available ? 1f : 0.45f) : 0f;
                ((BoxCollider2D)Button.PickColliders[0]).enabled=Shown && Available;
            }
        }

        internal static void Paint()
        {
            if(_randomFace!=null) _randomFace.Paint();
            if(_revertFace!=null) _revertFace.Paint();
        }

        internal static void Update(bool open)
        {
            if(_owner==null || _space==null || _random==null || _revert==null)return;
            string mode=(LevelLibraryPlugin.LocalPageActive(_owner)?"local":LevelLibraryPlugin.LevelNet2?"enhanced":"vanilla")
                +"/"+UndergroundComputer.currentViewMode;
            Vector2 screen=new Vector2(Screen.width,Screen.height);
            bool moved=(_space.position-_lastPosition).sqrMagnitude>0.000001f || (_space.lossyScale-_lastScale).sqrMagnitude>0.000001f
                || (_space.rect.size-_lastSize).sqrMagnitude>0.000001f || screen!=_lastScreen;
            _lastPosition=_space.position; _lastScale=_space.lossyScale;
            _lastSize=_space.rect.size; _lastScreen=screen;
            bool switched=open && (!_wasOpen || mode!=_mode);
            if(switched || moved) { _placement.Invalidate(); _reportedLockedOverlap=false; _pendingAudit=true; _nextScan=0; }
            if(switched) { _settleUntil=Time.unscaledTime+0.3f; }
            _wasOpen=open; _mode=mode;
            if(moved) { _settleUntil=Time.unscaledTime+0.15f; _nextScan=0; }
            bool popup=DropdownMenu.dropdownDeployed;
            if(popup!=_lastPopup) { _lastPopup=popup; _nextScan=0; }
            if(!open || !Parts.PortalsOn) { Show(false); return; }
            // Dropdowns already mask other native buttons. Keep this pair out of their popup
            // overlays too, without moving it or changing the native dropdown behavior.
            if(popup) { Show(false); return; }
            if(_owner.featuredQuickInfoEnabled) { Show(false); return; }
            if(Time.unscaledTime<_settleUntil) { Show(false); return; }
            _randomFace.Label.text=PortalActions.Label;
            if(Time.unscaledTime>=_nextScan)
            {
                _nextScan=Time.unscaledTime+0.5f;
                _pair=_placement.Resolve(ComputePlacement);
                Show(_pair.Fits);
                List<ControlBox> controls=Controls(false);
                if(_pendingAudit) { _reportedLockedOverlap=Audit(controls); _pendingAudit=false; }
                else if(!_reportedLockedOverlap && Overlaps(controls))
                {
                    _reportedLockedOverlap=true;
                    LevelLibraryPlugin.LogInfo("LevelLibrary locked layout: new overlap; keeping footer position");
                    Audit(controls);
                }
            }
            Show(_pair.Fits);
        }

        private static ActionPair ComputePlacement()
        {
            List<ControlBox> controls=Controls(true);
            _height=Mathf.Max(100f,BoundsIn(_owner.difficultyDropdown.transform as RectTransform,true).H);
            _fontSize=Mathf.Max(70,_owner.difficultyDropdown.mainLabel.fontSize);
            _randomFace.Label.fontSize=_revertFace.Label.fontSize=_fontSize;
            // Native tab min width=500; native dropdown height=100/font=70 in prefab.
            // Accommodate actual localized font metrics without ever scaling font/height down.
            _width=Mathf.Max(500f,Mathf.Max(_randomFace.Label.preferredWidth,_revertFace.Label.preferredWidth)+60f);
            UiBounds grid=_grid!=null ? BoundsIn(_grid,true) : BoundsIn(_owner.featuredContentRect as RectTransform,true);
            UiBounds page=BoundsIn(_owner.pageIndicator.transform as RectTransform,true);
            UiBounds preferred=new UiBounds(grid.Right-(_width*2+ActionLayout.Gap),page.Y+(page.H-_height)*0.5f,_width*2+ActionLayout.Gap,_height);
            List<UiBounds> obstacles=new List<UiBounds>(); foreach(ControlBox c in controls)obstacles.Add(c.Bounds);
            ActionPair pair=ActionLayout.Place(Window(),preferred,_width,_height,obstacles);
            if(pair.Fits) { Place(_random,pair.Random); Place(_revert,pair.Revert); }
            else
            {
                // Keep the actual (hidden) rects at the rejected proposal so the audit
                // logs physical component bounds and every blocker, not fictional bounds.
                Place(_random,new UiBounds(preferred.X,preferred.Y,_width,_height));
                Place(_revert,new UiBounds(preferred.X+_width+ActionLayout.Gap,preferred.Y,_width,_height));
            }
            return pair;
        }

        private static void Show(bool shown)
        {
            bool available=PortalActions.HasAuthority(_owner) && !PortalActions.Busy && !_owner.CurrentlyLoading;
            _randomFace.Shown=_revertFace.Shown=shown;
            _randomFace.Available=available; _revertFace.Available=available && PortalActions.HasBackup;
            _randomFace.Paint(); _revertFace.Paint();
        }

        private static void Place(PickableBuildButton button, UiBounds bounds)
        {
            RectTransform rt=button.transform as RectTransform;
            rt.localScale=Vector3.one;
            rt.localPosition=new Vector3(bounds.X+bounds.W*0.5f,bounds.Y+bounds.H*0.5f,0);
            rt.sizeDelta=new Vector2(bounds.W,bounds.H);
            BoxCollider2D collider=(BoxCollider2D)button.PickColliders[0]; collider.offset=Vector2.zero; collider.size=rt.sizeDelta;
        }

        private static UiBounds BoundsIn(RectTransform rect, bool rest=false)
        {
            Vector3[] points=new Vector3[4]; rect.GetWorldCorners(points); return LocalBounds(points,rest ? rect : null);
        }

        private static Vector3 RestPoint(Transform source, Vector3 world)
        {
            Vector3 p=source.InverseTransformPoint(world);
            Transform node=source;
            for(;node!=null && node!=_space;node=node.parent)
            {
                Vector3 scale=node.localScale;
                PickableButton button=node.GetComponentInParent<PickableButton>();
                if(button!=null && button.scaleTarget==node && RestScale!=null)
                    scale=(Vector3)RestScale.GetValue(button);
                p=node.localPosition+node.localRotation*Vector3.Scale(p,scale);
            }
            return node==_space ? p : _space.InverseTransformPoint(p);
        }

        private static UiBounds LocalBounds(Vector3[] points, Transform restSource=null)
        {
            Vector3 p=restSource!=null ? RestPoint(restSource,points[0]) : _space.InverseTransformPoint(points[0]); Vector2 min=p,max=p;
            for(int i=1;i<points.Length;i++) { p=restSource!=null ? RestPoint(restSource,points[i]) : _space.InverseTransformPoint(points[i]); min=Vector2.Min(min,p); max=Vector2.Max(max,p); }
            return new UiBounds(min.x,min.y,max.x-min.x,max.y-min.y);
        }

        private static UiBounds ColliderBounds(Collider2D collider, bool rest=false)
        {
            BoxCollider2D box=collider as BoxCollider2D;
            Vector3[] points=new Vector3[4];
            if(box!=null)
            {
                Vector2 min=box.offset-box.size*0.5f,max=box.offset+box.size*0.5f;
                points[0]=box.transform.TransformPoint(new Vector3(min.x,min.y,0));
                points[1]=box.transform.TransformPoint(new Vector3(min.x,max.y,0));
                points[2]=box.transform.TransformPoint(new Vector3(max.x,max.y,0));
                points[3]=box.transform.TransformPoint(new Vector3(max.x,min.y,0));
            }
            else
            {
                Bounds b=collider.bounds;
                points[0]=new Vector3(b.min.x,b.min.y,b.center.z); points[1]=new Vector3(b.min.x,b.max.y,b.center.z);
                points[2]=new Vector3(b.max.x,b.max.y,b.center.z); points[3]=new Vector3(b.max.x,b.min.y,b.center.z);
            }
            return LocalBounds(points,rest ? collider.transform : null);
        }

        private static Camera CameraForUi()
        {
            Canvas canvas=_space.GetComponentInParent<Canvas>();
            return canvas==null || canvas.rootCanvas.renderMode==RenderMode.ScreenSpaceOverlay ? null
                : canvas.rootCanvas.worldCamera!=null ? canvas.rootCanvas.worldCamera : Camera.main;
        }

        private static UiBounds Window()
        {
            Camera camera=CameraForUi(); Vector2 a,b;
            RectTransformUtility.ScreenPointToLocalPointInRectangle(_space,Vector2.zero,camera,out a);
            RectTransformUtility.ScreenPointToLocalPointInRectangle(_space,new Vector2(Screen.width,Screen.height),camera,out b);
            Rect native=_space.rect;
            float left=Mathf.Max(native.xMin,Mathf.Min(a.x,b.x)),right=Mathf.Min(native.xMax,Mathf.Max(a.x,b.x));
            float bottom=Mathf.Max(native.yMin,Mathf.Min(a.y,b.y)),top=Mathf.Min(native.yMax,Mathf.Max(a.y,b.y));
            return new UiBounds(left,bottom,right-left,top-bottom);
        }

        private static bool Ours(Transform transform)
        { return transform==_random.transform || transform.IsChildOf(_random.transform) || transform==_revert.transform || transform.IsChildOf(_revert.transform); }

        private static bool Visible(Graphic graphic)
        {
            if(!graphic.isActiveAndEnabled || graphic.color.a<=0.001f || graphic.canvasRenderer.cull)return false;
            Transform node=graphic.transform;
            while(node!=null)
            {
                CanvasGroup group=node.GetComponent<CanvasGroup>();
                if(group!=null) { if(group.alpha<=0.001f)return false; if(group.ignoreParentGroups)break; }
                node=node.parent;
            }
            return true;
        }

        private static bool Transient(Transform node, List<Transform> tips)
        {
            if(Ours(node) || node.GetComponentInParent<Cursor>()!=null || node.GetComponentInParent<ControlTipUI>()!=null)return true;
            foreach(Transform tip in tips)if(node==tip || node.IsChildOf(tip))return true;
            return false;
        }

        private static List<ControlBox> Controls(bool rest)
        {
            List<ControlBox> boxes=new List<ControlBox>();
            InventoryBook book=_owner.GetComponentInParent<InventoryBook>(); Transform root=book!=null ? book.transform : _owner.transform;
            List<Transform> tips=new List<Transform>();
            foreach(PickableButton button in root.GetComponentsInChildren<PickableButton>(true))
                if(button.tipContainer!=null)tips.Add(button.tipContainer);
            UiBounds window=Window();
            // Reserve complete native card viewports even before a page finishes loading.
            // Empty card slots are not free space for a persistent action row.
            if(_grid!=null) boxes.Add(new ControlBox { Source=_grid,Kind="reserved native grid card area",Bounds=BoundsIn(_grid,rest) });
            if(_list!=null) boxes.Add(new ControlBox { Source=_list,Kind="reserved native list card area",Bounds=BoundsIn(_list,rest) });
            foreach(Collider2D collider in root.GetComponentsInChildren<Collider2D>(false))
            {
                if(!collider.enabled || Transient(collider.transform,tips))continue;
                UiBounds bounds=ColliderBounds(collider,rest);
                if(window.Intersects(bounds))boxes.Add(new ControlBox { Source=collider,Kind="collider",Bounds=bounds });
            }
            foreach(Graphic graphic in root.GetComponentsInChildren<Graphic>(false))
            {
                if(Transient(graphic.transform,tips) || !Visible(graphic))continue;
                if(graphic.GetComponentInParent<PickableButton>()==null && graphic.GetComponentInParent<DropdownMenu>()==null
                    && graphic.GetComponentInParent<SnapshotEntry>()==null && graphic.GetComponentInParent<Selectable>()==null)continue;
                UiBounds bounds=BoundsIn(graphic.rectTransform,rest);
                if(window.Intersects(bounds))boxes.Add(new ControlBox { Source=graphic,Kind="visible rect",Bounds=bounds });
            }
            foreach(SpriteRenderer sprite in root.GetComponentsInChildren<SpriteRenderer>(false))
            {
                if(Transient(sprite.transform,tips) || !sprite.enabled || sprite.color.a<=0.001f || sprite.GetComponentInParent<PickableButton>()==null)continue;
                Bounds b=sprite.bounds;
                UiBounds bounds=LocalBounds(new Vector3[] {
                    new Vector3(b.min.x,b.min.y,b.center.z),new Vector3(b.min.x,b.max.y,b.center.z),
                    new Vector3(b.max.x,b.min.y,b.center.z),new Vector3(b.max.x,b.max.y,b.center.z) },rest ? sprite.transform : null);
                if(window.Intersects(bounds))boxes.Add(new ControlBox { Source=sprite,Kind="visible sprite",Bounds=bounds });
            }
            return boxes;
        }

        private static Rect ScreenRect(UiBounds box)
        {
            Camera camera=CameraForUi();
            Vector2 min=RectTransformUtility.WorldToScreenPoint(camera,_space.TransformPoint(new Vector3(box.X,box.Y,0))), max=min;
            foreach(Vector3 point in new Vector3[] { new Vector3(box.X,box.Top,0),new Vector3(box.Right,box.Y,0),new Vector3(box.Right,box.Top,0) })
            { Vector2 p=RectTransformUtility.WorldToScreenPoint(camera,_space.TransformPoint(point)); min=Vector2.Min(min,p); max=Vector2.Max(max,p); }
            return Rect.MinMaxRect(min.x,min.y,max.x,max.y);
        }

        private static string PathOf(Transform transform)
        {
            string path=transform.name;
            for(Transform parent=transform.parent;parent!=null && parent!=_space;parent=parent.parent)path=parent.name+"/"+path;
            return path;
        }

        private static bool Isolated(PickableBuildButton button, PickableBuildButton other)
        {
            if(!HoverIsolation.Distinct(button.HoveredCursors,other.HoveredCursors)
                || !HoverIsolation.Distinct(button.scaleTarget,other.scaleTarget)
                || !HoverIsolation.Distinct(button.image,other.image) || button.image.transform!=button.transform
                || button.scaleTarget!=button.transform || button.PickColliders.Length!=1
                || button.PickColliders[0].GetComponent<PickableBuildButton>()!=button)return false;
            foreach(Outline outline in button.outlines)if(outline==null || outline.transform!=button.transform)return false;
            InventoryBook book=_owner.GetComponentInParent<InventoryBook>();
            Transform root=book!=null ? book.transform : _owner.transform;
            foreach(PickableButton control in root.GetComponentsInChildren<PickableButton>(true))
            {
                if(control==button)continue;
                if(ReferenceEquals(control.HoveredCursors,button.HoveredCursors) || control.scaleTarget==button.scaleTarget)return false;
                if(control.outlines!=null)foreach(Outline outline in control.outlines)if(button.outlines.Contains(outline))return false;
                if(control.PickColliders!=null)foreach(Collider2D collider in control.PickColliders)
                    if(ReferenceEquals(collider,button.PickColliders[0]))return false;
            }
            return true;
        }

        private static bool Overlaps(List<ControlBox> controls)
        {
            foreach(ControlBox control in controls)
                if(_pair.Random.Intersects(control.Bounds) || _pair.Revert.Intersects(control.Bounds))return true;
            return false;
        }

        private static bool Audit(List<ControlBox> controls)
        {
            int offenders=0;
            LevelLibraryPlugin.LogInfo("LevelLibrary layout check "+_mode+" screen="+Screen.width+"x"+Screen.height
                +" native height="+_height+" font="+_fontSize+" width="+_width+" controls="+controls.Count);
            foreach(PickableBuildButton button in new PickableBuildButton[] { _random,_revert })
            {
                UiBounds visual=BoundsIn(button.transform as RectTransform);
                UiBounds hit=ColliderBounds(button.PickColliders[0]);
                bool distinct=Isolated(button,button==_random ? _revert : _random);
                LevelLibraryPlugin.LogInfo("LevelLibrary "+button.name+" screen rect="+ScreenRect(visual)+" collider bounds="+ScreenRect(hit)
                    +" hover target="+button.scaleTarget.GetInstanceID()+" frame target="+button.image.GetInstanceID()
                    +" distinct="+distinct+" hover entries="+button.HoveredCursors.Count+" willShow="+_pair.Fits
                    +" colliderEnabled="+button.PickColliders[0].enabled);
                if(!distinct)offenders++;
                if(!Window().Contains(visual.Inflate(ActionLayout.Safety)))
                { offenders++; LevelLibraryPlugin.LogInfo("LevelLibrary layout offender: "+button.name+" outside computer/window bounds"); }
                foreach(ControlBox control in controls)
                    if(visual.Intersects(control.Bounds) || hit.Intersects(control.Bounds))
                    {
                        offenders++;
                        LevelLibraryPlugin.LogInfo("LevelLibrary layout offender: "+button.name+" intersects "+control.Kind+" "+PathOf(control.Source.transform)
                            +" rect="+ScreenRect(control.Bounds));
                    }
            }
            LevelLibraryPlugin.LogInfo(_pair.Fits && offenders==0 ? "LevelLibrary layout OK"
                : "LevelLibrary layout BLOCKED: offenders="+offenders+" full-size pair placed="+_pair.Fits+"; buttons hidden if no free area");
            return offenders>0;
        }

        internal static void AppendDiagnostic(StringBuilder text)
        {
            text.Append("Portal action footer: placed=").Append(_pair.Fits).Append(" nativeHeight=").Append(_height)
                .Append(" nativeFont=").Append(_fontSize).Append(" width=").Append(_width).Append('\n');
            if(_random==null || _revert==null)return;
            foreach(PickableBuildButton button in new PickableBuildButton[] { _random,_revert })
                text.Append(button.name).Append(" frame=").Append(ScreenRect(BoundsIn(button.transform as RectTransform)))
                    .Append(" hit=").Append(ScreenRect(ColliderBounds(button.PickColliders[0])))
                    .Append(" distinctHoverTarget=").Append(Isolated(button,button==_random?_revert:_random)).Append('\n');
        }
    }
}
