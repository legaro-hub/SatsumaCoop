using System;
using System.Collections.Generic;
using UnityEngine;
namespace MSCCoop;

// Local presentation and pointing only. All actions still go through the authenticated host game.
sealed class PubTableControls
{
    sealed class Target
    {
        public string Name; public Collider Collider; public PubCardWire.Action Action;
    }
    readonly List<GameObject> roots = new(); readonly List<Material> materials = new(); readonly List<Target> targets = new();
    Transform table; readonly Transform[] chairs = new Transform[2]; Transform cashSource;
    TextMesh dealerStake, playerStake, dealerScore, playerScore, status; GameObject dealerCash, playerCash;
    Font font; Vector3 forward, right; float surface;
    Target hovered; string prompt="";
    public string Prompt => prompt;
    public float Surface => surface;
    static readonly ushort[] Stakes = { 50,100,200,300,400,500,1000,2500,5000 };
    static bool Between(PubVenttiGame.Snapshot v) => v.Phase==PubVenttiGame.Phase.BetweenRounds || v.Phase==PubVenttiGame.Phase.Settled;
    public void Bind(Transform source, Transform dealer, Transform guest)
    {
        Clear(); table=source; chairs[0]=dealer; chairs[1]=guest;
        font=Font.CreateDynamicFontFromOSFont("Arial",48);
        forward=dealer.position-table.position; forward.y=0; forward.Normalize(); right=Vector3.Cross(Vector3.up,forward);
        surface=table.position.y+.365f;
        foreach(var c in table.GetComponents<Collider>()) if(!c.isTrigger && c.bounds.size.y<.15f) surface=Mathf.Max(surface,c.bounds.max.y);
        cashSource=HomeAdditions.Find("CABIN/Cabin/Ventti/Table/GAME/Gamestuff/bill_100mk_bunch");
        for(int i=0;i<2;i++)
        {
            var seat=NewRoot("chair"+i,chairs[i].position+Vector3.up*.22f); var box=seat.AddComponent<BoxCollider>(); box.isTrigger=true; box.size=new Vector3(.43f,.36f,.43f);
            targets.Add(new Target{Name="chair"+i,Collider=box,Action=i==0?PubCardWire.Action.Dealer:PubCardWire.Action.Player});
        }
        var deck=NewRoot("deck",Point(.265f,0));
        for(int i=0;i<5;i++) Box(deck.transform,new Vector3(0,.002f+i*.0018f,0),new Vector3(.07f,.0015f,.10f),new Color(.14f,.22f,.43f));
        AddTarget(deck,"deck",PubCardWire.Action.Hit,new Vector3(.09f,.035f,.12f));
        FlatText("ЕЩЁ",Point(.265f,-.095f),1,.009f);
        Paper("stand","ХВАТИТ",Point(-.265f,0),PubCardWire.Action.Stand);
        Paper("swap","СМЕНИТЬСЯ",Point(0,.03f),PubCardWire.Action.Swap);
        dealerCash=Cash("dealer-cash",Point(-.205f,.215f)); playerCash=Cash("player-cash",Point(.205f,-.215f));
        AddTarget(dealerCash,"dealer-cash",PubCardWire.Action.Stake,new Vector3(.15f,.05f,.09f));
        AddTarget(playerCash,"player-cash",PubCardWire.Action.Start,new Vector3(.15f,.05f,.09f));
        dealerStake=FlatText("",Point(-.205f,.295f),1,.008f); playerStake=FlatText("",Point(.205f,-.295f),-1,.008f);
        dealerScore=FlatText("",Point(.12f,.30f),1,.008f); playerScore=FlatText("",Point(-.12f,-.30f),-1,.008f);
        status=FlatText("ВЕНТТИ / 21",Point(0,-.045f),1,.007f);
    }
    Vector3 Point(float x,float z) => new Vector3(table.position.x,surface+.004f,table.position.z)+right*x+forward*z;
    GameObject NewRoot(string name,Vector3 position)
    {
        var go=new GameObject("SatsumaCoop стол "+name); go.transform.position=position; go.transform.rotation=Quaternion.LookRotation(forward,Vector3.up); go.transform.SetParent(table,true); roots.Add(go); return go;
    }
    void Box(Transform parent,Vector3 offset,Vector3 size,Color color)
    {
        var go=GameObject.CreatePrimitive(PrimitiveType.Cube); UnityEngine.Object.Destroy(go.GetComponent<Collider>()); go.transform.SetParent(parent,false); go.transform.localPosition=offset; go.transform.localScale=size;
        var mat=go.GetComponent<Renderer>().material; mat.color=color; materials.Add(mat);
    }
    void AddTarget(GameObject go,string name,PubCardWire.Action action,Vector3 size)
    {
        var box=go.AddComponent<BoxCollider>(); box.isTrigger=true; box.center=Vector3.up*.02f; box.size=size; targets.Add(new Target{Name=name,Collider=box,Action=action});
    }
    void Paper(string name,string text,Vector3 position,PubCardWire.Action action)
    {
        var root=NewRoot(name,position); Box(root.transform,Vector3.zero,new Vector3(.15f,.001f,.055f),new Color(.77f,.72f,.55f));
        AddTarget(root,name,action,new Vector3(.15f,.025f,.055f)); FlatText(text,position+Vector3.up*.003f,1,.008f);
    }
    TextMesh FlatText(string text,Vector3 position,int side,float size)
    {
        var go=NewRoot("надпись",position); go.transform.rotation=Quaternion.LookRotation(Vector3.down,forward*side);
        var mesh=go.AddComponent<TextMesh>(); mesh.font=font; mesh.fontSize=48; mesh.characterSize=size; mesh.anchor=TextAnchor.MiddleCenter; mesh.alignment=TextAlignment.Center; mesh.color=new Color(.07f,.06f,.04f); mesh.text=text;
        go.GetComponent<Renderer>().sharedMaterial=font.material; return mesh;
    }
    GameObject Cash(string name,Vector3 point)
    {
        var root=NewRoot(name,Vector3.zero); root.transform.rotation=Quaternion.identity;
        if(cashSource!=null)
        {
            var modelOrientation=Quaternion.Euler(-90,0,0); // Native bill mesh is XY; its thin local Z must face up.
            foreach(var filter in cashSource.GetComponentsInChildren<MeshFilter>(true))
            {
                var renderer=filter.GetComponent<MeshRenderer>(); if(filter.sharedMesh==null || renderer==null) continue;
                var go=new GameObject("Купюры"); go.transform.SetParent(root.transform,false);
                go.transform.localPosition=modelOrientation*(Quaternion.Inverse(cashSource.rotation)*(filter.transform.position-cashSource.position));
                go.transform.localRotation=modelOrientation*Quaternion.Inverse(cashSource.rotation)*filter.transform.rotation; go.transform.localScale=filter.transform.lossyScale;
                go.AddComponent<MeshFilter>().sharedMesh=filter.sharedMesh; go.AddComponent<MeshRenderer>().sharedMaterials=renderer.sharedMaterials;
            }
        }
        var renderers=root.GetComponentsInChildren<Renderer>(true);
        if(renderers.Length>0)
        {
            var b=renderers[0].bounds; foreach(var renderer in renderers)b.Encapsulate(renderer.bounds);
            var offset=new Vector3(b.center.x,b.min.y,b.center.z); foreach(Transform child in root.transform)child.localPosition-=offset;
            float scale=.13f/Mathf.Max(.001f,Mathf.Max(b.size.x,b.size.z));
            foreach(Transform child in root.transform){child.localPosition*=scale;child.localScale*=scale;}
        }
        else
        {
            for(int i=0;i<6;i++)Box(root.transform,Vector3.up*(.002f+i*.0015f),new Vector3(.13f,.001f,.065f),new Color(.47f,.54f,.34f));
            Box(root.transform,Vector3.up*.012f,new Vector3(.024f,.002f,.068f),new Color(.85f,.81f,.66f));
        }
        root.transform.position=point; root.transform.rotation=Quaternion.LookRotation(forward,Vector3.up); return root;
    }
    public void Refresh(PubVenttiGame.Snapshot v)
    {
        if(status==null || v==null) return;
        dealerStake.text="СТАВКА: "+v.Stake+" МК"; playerStake.text="СТАВКА: "+v.Stake+" МК";
        dealerScore.text=v.DealerCards.Length==0?"":v.DealerScore<0?"ОЧКИ: ?":"ОЧКИ: "+v.DealerScore;
        playerScore.text=v.PlayerCards.Length==0?"":"ОЧКИ: "+v.PlayerScore;
        status.text=v.Phase==PubVenttiGame.Phase.PlayerTurn?"ХОД ИГРОКА":v.Phase==PubVenttiGame.Phase.DealerTurn?"ХОД РАЗДАЮЩЕГО":v.Phase==PubVenttiGame.Phase.Settled?(v.Result==PubVenttiGame.Result.PlayerWin?"ВЫИГРАЛ ИГРОК":v.Result==PubVenttiGame.Result.DealerWin?"ВЫИГРАЛ РАЗДАЮЩИЙ":v.Result==PubVenttiGame.Result.Push?"НИЧЬЯ":"СТАВКИ ВОЗВРАЩЕНЫ"):"ВЕНТТИ / 21";
    }
    Target Pick(Ray ray,Transform player)
    {
        var hits=Physics.RaycastAll(ray,2.4f); Array.Sort(hits,(a,b)=>a.distance.CompareTo(b.distance));
        foreach(var hit in hits)
        {
            if(hit.collider==null || player!=null && hit.collider.transform.IsChildOf(player))continue;
            foreach(var target in targets)if(target.Collider==hit.collider)return target;
            if(!hit.collider.isTrigger)return null;
        }
        return null;
    }
    bool ActionFor(Target target,PubVenttiGame.Snapshot v,byte actor,bool seated,float scroll,out PubCardWire.Action action,out ushort amount,out string text)
    {
        action=target.Action; amount=0; text="";
        if(target.Name=="chair0" || target.Name=="chair1")
        {
            byte occupant=target.Name=="chair0"?v.Dealer:v.Player;
            if(seated || occupant!=byte.MaxValue)return false;
            text=target.Name=="chair0"?"Сесть: раздающий":"Сесть: игрок"; return true;
        }
        if(!seated)return false;
        bool mine=v.Phase==PubVenttiGame.Phase.PlayerTurn && v.Player==actor || v.Phase==PubVenttiGame.Phase.DealerTurn && v.Dealer==actor;
        if(target.Name=="deck")
        {
            if(Between(v) && v.Player==actor){action=PubCardWire.Action.Start;text="Начать раздачу — ставка "+v.Stake+" мк с каждого";return v.Dealer!=byte.MaxValue;}
            text="Ещё карту";return mine;
        }
        if(target.Name=="stand"){text="Хватит";return mine;}
        if(target.Name=="swap"){text="Поменяться местами";return Between(v) && v.Dealer!=byte.MaxValue && v.Player!=byte.MaxValue;}
        if(target.Name=="dealer-cash")
        {
            if(v.Dealer!=actor || !Between(v))return false;
            int index=Array.IndexOf(Stakes,(ushort)v.Stake); int direction=scroll<0?-1:1; amount=Stakes[(index+direction+Stakes.Length)%Stakes.Length];
            text="Ставка: "+v.Stake+" мк. ЛКМ / колесо → "+amount+" мк";return true;
        }
        if(target.Name=="player-cash"){text="Принять ставку "+v.Stake+" мк и начать";return v.Player==actor && Between(v) && v.Dealer!=byte.MaxValue;}
        return false;
    }
    public void Update(Transform camera,Transform player,PubVenttiGame.Snapshot view,byte actor,bool seated,bool allow,Func<PubCardWire.Action,ushort,bool> request)
    {
        prompt="";hovered=null;if(!allow || camera==null || view==null)return;
        hovered=Pick(new Ray(camera.position,camera.forward),player);if(hovered==null)return;
        float scroll=Input.GetAxis("Mouse ScrollWheel");
        if(ActionFor(hovered,view,actor,seated,scroll,out var action,out var amount,out var text))
        {
            prompt=text+" [ЛКМ]"; if(Input.GetMouseButtonDown(0) || hovered.Name=="dealer-cash" && Mathf.Abs(scroll)>.01f)request(action,amount);
        }
    }
    public void Clear()
    {
        foreach(var go in roots)if(go!=null)UnityEngine.Object.Destroy(go);roots.Clear();targets.Clear();
        foreach(var mat in materials)if(mat!=null)UnityEngine.Object.Destroy(mat);materials.Clear();table=null;prompt="";hovered=null;
    }
}
