using System;
using System.Collections.Generic;
using System.Globalization;

namespace CoopSteamPresenceProposal
{
    // Source-only protocol core. No Steam/native calls, Harmony registration or game init.
    // A separate worker adapter must authenticate its private-pipe owner nonce and send
    // the returned ACK; a game adapter must match nonce+sequence before publishing success.
    public sealed class PresenceRequest
    {
        public string Nonce { get; set; }
        public long Sequence { get; set; }
        public string Key { get; set; }
        public string Value { get; set; }
    }
    public sealed class PresenceAck
    {
        public string Nonce { get; set; }
        public long Sequence { get; set; }
        public bool Success { get; set; }
        public int Attempts { get; set; }
        public string Error { get; set; }
        public uint ObservedAppId { get; set; }
    }
    public sealed class PresenceWorker
    {
        sealed class Committed { public PresenceRequest Request; public PresenceAck Ack; }
        readonly string nonce;
        readonly Dictionary<long,Committed> committed=new Dictionary<long,Committed>();
        readonly Queue<long> order=new Queue<long>();
        long greatestSequence;
        bool stopped;
        public PresenceWorker(string ownerNonce)
        {
            if(!Guid.TryParseExact(ownerNonce,"N",out _))throw new ArgumentException("Expected fresh owner nonce");
            nonce=ownerNonce;
        }
        public void Stop(){stopped=true;committed.Clear();order.Clear();}
        public PresenceAck Apply(PresenceRequest request,Func<string,string,bool> api)
        {
            if(stopped || request==null || request.Nonce!=nonce || request.Sequence<=0 || request.Key!="connect" || !ValidValue(request.Value))
                return Ack(request,false,0,"Rejected owner or request");
            if(committed.TryGetValue(request.Sequence,out var prior))
                return prior.Request.Key==request.Key && prior.Request.Value==request.Value ? Clone(prior.Ack) : Ack(request,false,0,"Conflicting replay");
            if(request.Sequence<=greatestSequence)return Ack(request,false,0,"Expired sequence");
            greatestSequence=request.Sequence;
            bool accepted=false;int attempts=0;string error="API rejected presence";
            for(int i=0;i<3;i++){
                attempts++;
                try{accepted=api(request.Key,request.Value);error=accepted?null:"API rejected presence";}
                catch{error="Presence API exception";}
                // Keep the three-attempt ACK. PresencePublisher owns the delay between commands.
                if(accepted)break;
            }
            var result=Ack(request,accepted,attempts,error);
            committed.Add(request.Sequence,new Committed{Request=new PresenceRequest{Nonce=request.Nonce,Sequence=request.Sequence,Key=request.Key,Value=request.Value},Ack=Clone(result)});
            order.Enqueue(request.Sequence);
            while(order.Count>64)committed.Remove(order.Dequeue());
            return result;
        }
        static bool ValidValue(string value)
        {
            if(value=="")return true; // Remove only owned connect key; never ClearRichPresence here.
            const string prefix="+connect_lobby ";
            return value!=null && value.StartsWith(prefix,StringComparison.Ordinal) && value.Length<=64 &&
                ulong.TryParse(value.Substring(prefix.Length),NumberStyles.None,CultureInfo.InvariantCulture,out var lobby) && lobby!=0;
        }
        static PresenceAck Ack(PresenceRequest r,bool success,int attempts,string error)=>new PresenceAck{Nonce=r?.Nonce,Sequence=r?.Sequence??0,Success=success,Attempts=attempts,Error=error};
        static PresenceAck Clone(PresenceAck a)=>new PresenceAck{Nonce=a.Nonce,Sequence=a.Sequence,Success=a.Success,Attempts=a.Attempts,Error=a.Error,ObservedAppId=a.ObservedAppId};
    }

    // Nonblocking host-side ACK deadline/retry state. The adapter supplies monotonic time
    // and checks exact live NetNode+bridge+host lobby ownership before every Tick/send.
    public sealed class PresencePublisher
    {
        readonly string nonce;
        readonly string value;
        long sequence;
        int commands;
        double due;
        bool stopped,waiting;
        public bool Published { get; private set; }
        public bool Failed { get; private set; }
        public PresencePublisher(string ownerNonce,string ownedConnectValue)
        {
            if(!Guid.TryParseExact(ownerNonce,"N",out _))throw new ArgumentException("Expected fresh owner nonce");
            nonce=ownerNonce;value=ownedConnectValue;
        }
        public PresenceRequest Tick(double monotonicSeconds,bool exactOwnerStillActive)
        {
            if(stopped || !exactOwnerStillActive){Stop();return null;}
            if(Failed || monotonicSeconds<due)return null;
            if(waiting){waiting=false;if(commands>=3){Failed=true;Published=false;return null;}}
            if(Published){Published=false;commands=0;}
            commands++;sequence++;waiting=true;due=monotonicSeconds+2;
            return new PresenceRequest{Nonce=nonce,Sequence=sequence,Key="connect",Value=value};
        }
        public bool Accept(PresenceAck ack,double monotonicSeconds,bool exactOwnerStillActive)
        {
            if(stopped || !exactOwnerStillActive || !waiting || ack==null || ack.Nonce!=nonce || ack.Sequence!=sequence || monotonicSeconds>due)return false;
            waiting=false;Published=ack.Success;
            if(ack.Success){commands=0;due=monotonicSeconds+30;}
            else if(commands>=3){Failed=true;due=double.PositiveInfinity;}
            else due=monotonicSeconds+.25;
            return true;
        }
        public void Stop(){stopped=true;waiting=false;Published=false;}
    }
}
