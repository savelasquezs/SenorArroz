using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SenorArroz.Application.Common.Helpers;
using SenorArroz.Application.Common.Interfaces;
namespace SenorArroz.Application.Common.Services;
public class BranchBusinessHoursService(IApplicationDbContext db):IBranchBusinessHoursService
{
 private static readonly string[] Names=["Domingo","Lunes","Martes","Miércoles","Jueves","Viernes","Sábado"];
 public async Task<IReadOnlyList<BranchBusinessHourDto>> GetBusinessHours(int branchId,CancellationToken ct=default)=>(await GetBusinessHoursMany([branchId],ct))[branchId];
 public async Task<IReadOnlyDictionary<int,IReadOnlyList<BranchBusinessHourDto>>> GetBusinessHoursMany(IEnumerable<int> branchIds,CancellationToken ct=default)
 {
  var data=await LoadSchedules(branchIds,ct);
  return data.Hours;
 }
 private async Task<(IReadOnlyDictionary<int,IReadOnlyList<BranchBusinessHourDto>> Hours, HashSet<int> JanuaryClosure)> LoadSchedules(IEnumerable<int> branchIds,CancellationToken ct)
 {
  var ids=branchIds.Distinct().ToList();
  var rows=await db.BranchBusinessHours.AsNoTracking().Where(x=>ids.Contains(x.BranchId)).OrderBy(x=>x.DisplayOrder).Select(x=>new { x.TenantId, x.BranchId, Hour=new BranchBusinessHourDto(x.Id,x.BranchId,x.DayOfWeek,x.OpenTime,x.CloseTime,x.IsClosed,x.DisplayOrder) }).ToListAsync(ct);
  var hours=ids.ToDictionary(id=>id,id=>WithFallback(id,rows.Where(x=>x.BranchId==id).Select(x=>x.Hour).ToList()));
  var closure=rows.Where(x=>x.TenantId==1 && x.BranchId is 1 or 2).Select(x=>x.BranchId).ToHashSet();
  return (hours,closure);
 }
 public async Task<string> GetBusinessHoursAsText(int branchId,CancellationToken ct=default){var rows=await GetBusinessHours(branchId,ct);return string.Join(Environment.NewLine,rows.OrderBy(x=>x.DisplayOrder).Select(x=>$"{Names[(int)x.DayOfWeek]}: {(x.IsClosed?"Cerrado":$"{Format(x.OpenTime)} - {Format(x.CloseTime)}")}"));}
 public async Task<BranchBusinessHoursEvaluation> Evaluate(int branchId,DateTime nowUtc,CancellationToken ct=default)
 {
  var evaluations=await EvaluateMany([branchId],nowUtc,ct);
  return evaluations[branchId];
 }
 public async Task<IReadOnlyDictionary<int,BranchBusinessHoursEvaluation>> EvaluateMany(IEnumerable<int> branchIds,DateTime nowUtc,CancellationToken ct=default)
 {
  var ids=branchIds.Distinct().ToList();
  var (schedules,closure)=await LoadSchedules(ids,ct);
  return ids.ToDictionary(id=>id,id=>EvaluateRows(schedules[id],nowUtc,closure.Contains(id)));
 }
 private static IReadOnlyList<BranchBusinessHourDto> WithFallback(int branchId,IReadOnlyList<BranchBusinessHourDto> rows)=>rows.Count>0?rows:Enumerable.Range(0,7).Select(i=>new BranchBusinessHourDto(null,branchId,(DayOfWeek)((i+1)%7),null,null,true,i)).ToList();
 private static BranchBusinessHoursEvaluation EvaluateRows(IReadOnlyCollection<BranchBusinessHourDto> rows,DateTime nowUtc,bool januaryClosure)
 {
  if(!IsValidConfiguredSchedule(rows))return new(false,false,null,null,null);
  var schedule=rows.ToDictionary(x=>x.DayOfWeek);
  var nowLocal=ColombiaTimeHelper.GetNowInColombiaFromUtc(nowUtc);
  // Santander y Manrique conservan su horario semanal al terminar el cierre.
  bool ClosedOn(DateTime date) => januaryClosure && date is { Year: 2027, Month: 1, Day: <= 12 };
  var searchDays = januaryClosure ? 7 + 12 : 7;
  var today=schedule[nowLocal.DayOfWeek];
  var localTime=TimeOnly.FromDateTime(nowLocal);
  if(!ClosedOn(nowLocal)&&!today.IsClosed&&localTime>=today.OpenTime!.Value&&localTime<today.CloseTime!.Value)
  {
   var closingAtLocal=nowLocal.Date.Add(today.CloseTime.Value.ToTimeSpan());
   return new(true,true,null,null,ColombiaTimeHelper.ConvertColombiaToUtc(closingAtLocal));
  }
  DateTime? closedAtLocal=null;
  for(var offset=0;offset<=searchDays;offset++)
  {
   var date=nowLocal.Date.AddDays(-offset);
   var row=schedule[date.DayOfWeek];
   if(row.IsClosed||ClosedOn(date))continue;
   var candidate=date.Add(row.CloseTime!.Value.ToTimeSpan());
   if(candidate<=nowLocal&&(closedAtLocal is null||candidate>closedAtLocal))closedAtLocal=candidate;
  }
  DateTime? nextOpeningLocal=null;
  for(var offset=0;offset<=searchDays;offset++)
  {
   var date=nowLocal.Date.AddDays(offset);
   var row=schedule[date.DayOfWeek];
   if(row.IsClosed||ClosedOn(date))continue;
   var candidate=date.Add(row.OpenTime!.Value.ToTimeSpan());
   if(candidate>nowLocal&&(nextOpeningLocal is null||candidate<nextOpeningLocal))nextOpeningLocal=candidate;
  }
  return new(true,false,closedAtLocal is null?null:ColombiaTimeHelper.ConvertColombiaToUtc(closedAtLocal.Value),nextOpeningLocal is null?null:ColombiaTimeHelper.ConvertColombiaToUtc(nextOpeningLocal.Value),null);
 }
 private static bool IsValidConfiguredSchedule(IReadOnlyCollection<BranchBusinessHourDto> rows)
 {
  if(rows.Count!=7||rows.Select(x=>x.DayOfWeek).Distinct().Count()!=7||rows.All(x=>x.IsClosed))return false;
  return rows.All(x=>x.IsClosed?x.OpenTime is null&&x.CloseTime is null:x.OpenTime is not null&&x.CloseTime is not null&&x.CloseTime>x.OpenTime);
 }
 private static string Format(TimeOnly? t)=>t?.ToString("h:mm tt",CultureInfo.InvariantCulture)??"Sin definir";
}
