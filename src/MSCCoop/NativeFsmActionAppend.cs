using System;
using HutongGames.PlayMaker;
namespace MSCCoop;

// Update the live PlayMaker Actions cache explicitly. Keep the actual marker
// reference instead of inferring it from a later array index after injection.
static class NativeFsmActionAppend
{
 public static void Append(FsmState state,FsmStateAction marker)
 {
  if(state==null)throw new ArgumentNullException("state");if(marker==null)throw new ArgumentNullException("marker");
  var native=state.Actions;var combined=new FsmStateAction[native.Length+1];Array.Copy(native,combined,native.Length);
  marker.Init(state);combined[native.Length]=marker;state.Actions=combined;
 }
 public static void Remove(FsmState state,FsmStateAction marker)
 {
  if(state==null||marker==null)return;var native=state.Actions;int count=0;foreach(var action in native)if(action!=marker)count++;
  if(count!=native.Length){var kept=new FsmStateAction[count];int index=0;foreach(var action in native)if(action!=marker)kept[index++]=action;state.Actions=kept;}
  state.ActiveActions.Remove(marker);
 }
}
