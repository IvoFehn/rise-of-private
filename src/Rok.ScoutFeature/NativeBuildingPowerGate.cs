using System;
using System.IO;
using System.Linq;
namespace Rok.PowerV131;
internal static class NativeBuildingPowerGate {
internal static void Require(int type,long schema,int level,int state,bool militaryAdmitted,int[] _shopConstructionTypes,int[] _progressionRows,bool _siegeAdmitted,bool _archeryAdmitted,bool _wall3Admitted,bool _hall4Admitted) {
if(schema==0 && militaryAdmitted && type is 10 or 11 && ((state==2 && level==1) || (state==1 && level==2)))return;
if(schema!=0 || !(_shopConstructionTypes.Contains(type) && state==3 && level==0) && !(_progressionRows.Contains(type*100+(state==2?level+1:level)) && state is 1 or 2 && level>=1) && (type is not (1 or 6 or 9 or 14 or 2 or 3 or 28 or 10 or 11 or 12) || (type==12 && !_siegeAdmitted) || (type==11 && !_archeryAdmitted) || (type is 2 or 3 ? !((state==3 && level==0) || (state==1 && level==1)) : type is 28 or 10 or 11 or 12 ? !((state==3 && level==0) || (state==1 && level==1)) : type==6 ? !((state==2 && (level==1 || (_wall3Admitted && level==2))) || (state==1 && (level is 1 or 2 || (_wall3Admitted && level==3)))) : type==14 ? !((state==3 && level==0) || (state==2 && level==1) || (state==1 && level is 1 or 2)) : type==1 ? !((state==2 && (level==2 || (_hall4Admitted && level==3))) || (state==1 && (level is 2 or 3 || (_hall4Admitted && level==4)))) : state!=1)))throw new NotSupportedException("Building power variant needs a new native gate");
}
}
