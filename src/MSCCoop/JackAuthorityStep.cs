using System;
using HutongGames.PlayMaker;
using UnityEngine;

namespace MSCCoop;

// Owns no force formula. All original native actions enter exactly once after
// the jack and its supported load have completed their authority transactions.
sealed class JackAuthorityStep(FsmState state,FsmStateAction[] native,ObjectSync objects,Transform jack,Transform lift,Func<bool> remote,Func<bool> active,Action<Action> suppressRemote) : FsmStateAction
{
    bool entered,remoteStep,aborted,sessionEntry;
    float started;
    public override void Awake(){foreach(var action in native){action.Init(state);action.Awake();}}
    public override void OnEnter()
    {
        entered=aborted=false;remoteStep=remote();sessionEntry=active();started=Time.realtimeSinceStartup;
        if(!remoteStep&&sessionEntry)objects.ClaimLoad(jack,lift);
        TryEnter();
    }
    bool TryEnter()
    {
        if(aborted)return false;
        if(!entered)
        {
            if(!remoteStep&&sessionEntry&&active()&&!objects.IsLoadPhysicsReady(jack,lift))
            {
                objects.ClaimLoad(jack,lift);
                if(Time.realtimeSinceStartup-started>10){aborted=true;objects.CancelLoadClaim(jack,lift);Finish();}
                return false;
            }
            // A disconnected session must not replay a queued multiplayer use.
            if(!remoteStep&&sessionEntry&&!active()){aborted=true;Finish();return false;}
            entered=true;
            foreach(var action in native)
            {
                if(!action.Enabled)continue;
                action.Init(state);action.Finished=false;action.Active=true;Run(action.OnEnter);
            }
        }
        Complete();return !Finished;
    }
    void Run(Action callback){if(remoteStep)suppressRemote(callback);else callback();}
    void Complete(){foreach(var action in native)if(action.Enabled&&!action.Finished)return;Finish();}
    public override void OnUpdate(){bool already=entered;if(TryEnter()&&already){foreach(var action in native)if(action.Enabled&&!action.Finished)Run(action.OnUpdate);Complete();}}
    public override void OnFixedUpdate(){bool already=entered;if(TryEnter()&&already){foreach(var action in native)if(action.Enabled&&!action.Finished)Run(action.OnFixedUpdate);Complete();}}
    public override void OnLateUpdate(){bool already=entered;if(TryEnter()&&already){foreach(var action in native)if(action.Enabled&&!action.Finished)Run(action.OnLateUpdate);Complete();}}
    public override void OnExit(){if(entered)foreach(var action in native)if(action.Enabled){Run(action.OnExit);action.Active=false;}entered=false;}
}
