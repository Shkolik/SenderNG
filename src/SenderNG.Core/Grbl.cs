
/*

Copyright (c) 2018-2022 Io Engineering (Terje Io)

Copyright (c) 2026 Andrew Shkolik

All rights reserved.

Redistribution and use in source and binary forms, with or without modification,
are permitted provided that the following conditions are met:

· Redistributions of source code must retain the above copyright notice, this
list of conditions and the following disclaimer.

· Redistributions in binary form must reproduce the above copyright notice, this
list of conditions and the following disclaimer in the documentation and/or
other materials provided with the distribution.

· Neither the name of the copyright holder nor the names of its contributors may
be used to endorse or promote products derived from this software without
specific prior written permission.

THIS SOFTWARE IS PROVIDED BY THE COPYRIGHT HOLDERS AND CONTRIBUTORS "AS IS" AND
ANY EXPRESS OR IMPLIED WARRANTIES, INCLUDING, BUT NOT LIMITED TO, THE IMPLIED
WARRANTIES OF MERCHANTABILITY AND FITNESS FOR A PARTICULAR PURPOSE ARE
DISCLAIMED. IN NO EVENT SHALL THE COPYRIGHT OWNER OR CONTRIBUTORS BE LIABLE FOR
ANY DIRECT, INDIRECT, INCIDENTAL, SPECIAL, EXEMPLARY, OR CONSEQUENTIAL DAMAGES
(INCLUDING, BUT NOT LIMITED TO, PROCUREMENT OF SUBSTITUTE GOODS OR SERVICES;
LOSS OF USE, DATA, OR PROFITS; OR BUSINESS INTERRUPTION) HOWEVER CAUSED AND ON
ANY THEORY OF LIABILITY, WHETHER IN CONTRACT, STRICT LIABILITY, OR TORT
(INCLUDING NEGLIGENCE OR OTHERWISE) ARISING IN ANY WAY OUT OF THE USE OF THIS
SOFTWARE, EVEN IF ADVISED OF THE POSSIBILITY OF SUCH DAMAGE.

*/

/*
 * Grbl.cs - part of CNC Controls library (portable net10.0)
 * Original v0.44 / Io Engineering - stripped WPF refs for SenderNG
 * Trimmed to the legacy types the ported engine still references.
 */

using System;
using System.Collections.Generic;
using CNC.GCode;

namespace CNC.Core
{
    public static class GrblConstants
    {
        public const int X_AXIS=0, Y_AXIS=1, Z_AXIS=2, A_AXIS=3, B_AXIS=4, C_AXIS=5, U_AXIS=6, V_AXIS=7, W_AXIS=8;
    }

    public class CoordinateValues<T> : ViewModelBase
    {
        private T[] arr = new T[9];
        private bool _suspend=false;
        public int Length => 9;
        public bool SuspendNotifications { get=>_suspend; set=>_suspend=value; }
        public T this[int i] { get => arr[i]; set { if(!EqualityComparer<T>.Default.Equals(arr[i],value)){ arr[i]=value; if(!_suspend) OnPropertyChanged("XYZABCUVW".Substring(i,1)); } } }
        public T[] Array => arr;
    }

    public class Position : ViewModelBase
    {
        public Position() { for(int i=0;i<Values.Length;i++) Values[i]=double.NaN; Values.PropertyChanged += (s,e)=>OnPropertyChanged(e.PropertyName ?? ""); }
        public Position(string v){ this.Values.PropertyChanged += (s,e)=>OnPropertyChanged(e.PropertyName ?? ""); Parse(v); }
        public bool Parse(string values){ try{ var p=Dbl.ParseList(values); for(int i=0;i<p.Length;i++) Values[i]=p[i]; return true;}catch{return false;}}
        public void Clear(){ for(int i=0;i<Values.Length;i++) Values[i]=double.NaN; }
        public CoordinateValues<double> Values { get; } = new CoordinateValues<double>();
        public double X { get=>Values[0]; set=>Values[0]=value; }
        public double Y { get=>Values[1]; set=>Values[1]=value; }
        public double Z { get=>Values[2]; set=>Values[2]=value; }
        public double A { get=>Values[3]; set=>Values[3]=value; }
        public double B { get=>Values[4]; set=>Values[4]=value; }
        public double C { get=>Values[5]; set=>Values[5]=value; }
        public double U { get=>Values[6]; set=>Values[6]=value; }
        public double V { get=>Values[7]; set=>Values[7]=value; }
        public double W { get=>Values[8]; set=>Values[8]=value; }
    }

    public class CoordinateSystem : Position
    {
        string _code="";
        public CoordinateSystem():base(){}
        public CoordinateSystem(string code,string data):base(data){ Code=code; }
        public int Id { get; set; }
        public string Code { get=>_code; set{_code=value; OnPropertyChanged();} }
    }
    public class Tool : Position
    {
        public Tool(string code):base(){ Code=code; }
        public Tool(string code,string offsets):base(offsets){ Code=code; }
        public string Code { get; set; }
        double _r; public double R { get=>_r; set{_r=value; OnPropertyChanged();} }
    }

    public static class GrblInfo
    {
        // Read-only convenience facade over the ambient GrblInfoState instance.
        // RealGrblService writes the DI singleton per connect (wired in HostSetup);
        // the parser/expression code below keeps reading these members. Tests
        // construct isolated GrblInfoState instances and never mutate the ambient.
        public static GrblInfoState Current { get; set; } = new();
        // DefaultAxisLetters is the no-remap fallback when a connect's handshake
        // reports no [AXS:] letters.
        public const string DefaultAxisLetters = "XYZABCUVW";
        public static string AxisLetters => Current.AxisLetters;

        /// <summary>The active profile's CAM letter aliases (letter → axis index).</summary>
        public static IReadOnlyDictionary<char, int> AxisAliases => Current.AxisAliases;
        public static int NumAxes => Current.NumAxes;
    }

    // Legacy setting ids the ported engine still reads (travel settings base).
    public enum GrblSetting { MaxTravelBase=130 }
    [Flags] public enum Signals : int { Off=0, LimitX=1<<0, LimitY=1<<1, LimitZ=1<<2, LimitA=1<<3, LimitB=1<<4, LimitC=1<<5, LimitU=1<<6, LimitV=1<<7, LimitW=1<<8, EStop=1<<9, Probe=1<<10, Reset=1<<11, SafetyDoor=1<<12, Hold=1<<13, CycleStart=1<<14, BlockDelete=1<<15, OptionalStop=1<<16, ProbeDisconnected=1<<17, MotorWarning=1<<18, MotorFault=1<<19 }
}
