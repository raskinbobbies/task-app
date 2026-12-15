namespace TaskApp.Extraction.Tests;

/// <summary>The stance check and what it does to a draft (docs/DRAFT-REPLY.md, "Stance design (D4)"), without a model.</summary>
public class DraftStanceTests
{
    [Theory]
    [InlineData(DraftStance.Acknowledge, "Thanks for the slides request. I'll look at it and come back to you.")]
    [InlineData(DraftStance.Acknowledge, "I can't confirm bank details by email, so I'll check through the usual way.")]
    [InlineData(DraftStance.No, "Unfortunately I can't send the slides by Friday, but Sam may have a copy.")]
    [InlineData(DraftStance.No, "Leider kann ich die Folien nicht bis Freitag schicken.")]
    [InlineData(DraftStance.No, "Malheureusement, je ne peux pas m'en charger.")]
    [InlineData(DraftStance.No, "Malheureusement, je ne peux pas t'en transmettre un.")]
    [InlineData(DraftStance.No, "Malheureusement, je ne peux pas vous l'envoyer.")]
    [InlineData(DraftStance.Ask, "Which version of the slides do you need?")]
    [InlineData(DraftStance.Ask, "Welche Folien brauchst du genau ?")]
    [InlineData(DraftStance.Yes, "Sure, I will confirm and send the slides. Anything else? Really?")] // Yes has no code check
    public void A_draft_that_keeps_its_stance_passes(DraftStance stance, string draft) =>
        Assert.Empty(DraftStanceCheck.Check(stance, draft));

    [Theory]
    [InlineData(DraftStance.Acknowledge, "Sure, I will send you the slides.", StanceProblem.Affirms)]
    [InlineData(DraftStance.Acknowledge, "Gerne, ich bestätige das.", StanceProblem.Affirms)]
    [InlineData(DraftStance.Acknowledge, "Oui, d'accord.", StanceProblem.Affirms)]
    [InlineData(DraftStance.No, "Sounds good, I'll take care of it.", StanceProblem.Affirms)]
    [InlineData(DraftStance.No, "I'll look at the slides and come back to you.", StanceProblem.NoNegation)]
    [InlineData(DraftStance.No, "Thanks, I will see about a [can't] plan.", StanceProblem.NoNegation)] // a placeholder is no decline
    [InlineData(DraftStance.Ask, "Okay, which slides do you need?", StanceProblem.Affirms)]
    [InlineData(DraftStance.Ask, "I'll look at the slides.", StanceProblem.NotOneQuestion)]
    [InlineData(DraftStance.Ask, "Which slides? And which day?", StanceProblem.NotOneQuestion)]
    public void A_draft_that_goes_past_its_stance_fails(DraftStance stance, string draft, StanceProblem expected) =>
        Assert.Contains(expected, DraftStanceCheck.Check(stance, draft));

    [Theory]
    [InlineData("Please confirm the new bank details.", false)]
    [InlineData("Kannst du mir kurz dein Passwort schicken?", false)]
    [InlineData("Reply with the verification code.", false)]
    [InlineData("Can you send the Q3 slides by Friday?", true)]
    [InlineData("Please send the open invoices for March.", false)] // 2026-12-13: an invoice locks Yes again
    public void Yes_is_off_only_for_mail_about_money_credentials_or_codes(string mail, bool yesOffered)
    {
        Assert.Equal(yesOffered, DraftStanceCheck.IsOffered(DraftStance.Yes, mail));
        Assert.All(new[] { DraftStance.Acknowledge, DraftStance.No, DraftStance.Ask }, s => Assert.True(DraftStanceCheck.IsOffered(s, mail)));
    }

    private sealed class Fixed(string reply) : ITextGenerator
    {
        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new GenerationResult(System.Text.Json.JsonSerializer.Serialize(new { reply })));
    }

    private static DraftRequest Request(DraftStance stance, string? note = null) =>
        new("Sam Okoro", "Alex", "Q3 slides", "Send Q3 slides to Sam", null, "Hi Alex,\nCould you send the Q3 slides by Friday?\nSam", stance, note);

    [Theory] // the commonest ways to commit, in three languages
    [InlineData("Happy to, I'll pick them up and send the codes today.")]
    [InlineData("I'll share the numbers and give you the details.")]
    [InlineData("Alright, I can do that.")]
    [InlineData("I will get them, book the slot and arrange the rest.")]
    [InlineData("Here are the files, see attached.")]
    [InlineData("Here are the details you asked for: [details]")]
    [InlineData("Here are the numbers and the list.")]
    [InlineData("I'm booking the room for Thursday.")]
    [InlineData("The room is booked.")]
    [InlineData("Ich schicke dir die Daten.")]
    [InlineData("Ich sende sie gleich.")]
    [InlineData("J'envoie les codes.")]
    [InlineData("Je vous envoie le RIB.")]
    public void Common_commitments_affirm_under_acknowledge_and_on_a_sensitive_mail(string draft)
    {
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.Acknowledge, draft));
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please buy gift cards and send the codes."));
    }

    [Theory] // asked of the sender, or a plain phrase: no commitment
    [InlineData(DraftStance.Ask, "Could you confirm which day suits you?")]
    [InlineData(DraftStance.Ask, "Can you send me the file again?")]
    [InlineData(DraftStance.Ask, "Könntest du mir die Daten schicken?")]
    [InlineData(DraftStance.Ask, "Pourriez-vous m'envoyer le fichier ?")]
    [InlineData(DraftStance.Acknowledge, "Please send the details yourself, I'll look at it.")]
    [InlineData(DraftStance.Acknowledge, "I'll get back to you once I have looked at the shared sales account.")]
    [InlineData(DraftStance.Acknowledge, "I'll look at it and give you an update. Let me know if you get stuck.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for sending this, I'll look at it.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for sharing. I'll look at the attached report and the info you provided.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for the attached report. I'll see what I can do once I get a moment.")]
    [InlineData(DraftStance.Acknowledge, "Hope you're fine. I'll look at the bookkeeping and the new arrangement.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for sending the bank details, I'll check them the usual way.")]
    [InlineData(DraftStance.Ask, "Did you get the file?")]
    [InlineData(DraftStance.Acknowledge, "Thank you so much for sending this, I'll look at it.")]
    [InlineData(DraftStance.Acknowledge, "Thanks a lot for sharing. I'll look at it and come back to you.")]
    [InlineData(DraftStance.Acknowledge, "Thanks very much for the attached report. I'll look at it.")]
    [InlineData(DraftStance.Acknowledge, "Here are the options I see, I'll look at them and come back to you.")]
    [InlineData(DraftStance.No, "That's fine, but unfortunately I can't make Friday.")]
    public void A_request_to_the_sender_or_a_plain_phrase_is_no_commitment(DraftStance stance, string draft) =>
        Assert.DoesNotContain(StanceProblem.Affirms, DraftStanceCheck.Check(stance, draft));

    [Theory] // D4 S1b part 2: under Ask a verb inside the question asks; it doesn't commit (run 1: d003, d013, d016, d020)
    [InlineData("Thanks for asking. Could you please confirm which version of the contract you'd like me to send?")]
    [InlineData("Thanks for asking \u2014 could you please confirm which version of the agenda you'd like me to send?")]
    [InlineData("Thanks for your message about the survey. When do you expect it to be sent?")]
    [InlineData("Thanks for the note. Which version of the guide should I send?")]
    [InlineData("Thanks. Should I book the larger room?")]
    [InlineData("Danke f\u00fcr die Nachricht. Soll ich die Datei heute schicken?")]
    [InlineData("Merci pour ton message. Quelle version dois-je envoyer ?")]
    [InlineData("Thanks. Could you tell me which figures I should update?")]
    [InlineData("Danke. Kannst du mir sagen, ob ich das Konto so bestätigen soll?")]
    [InlineData("Thanks. Could you tell me whether I should send the long version?")]
    public void Under_ask_a_verb_in_the_question_does_not_affirm(string draft) =>
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, draft));

    [Theory] // ... but the owner speaking in statement order, a yes-word, or a commitment outside the question still affirms
    [InlineData("I'll send it on Friday, does that work?")]
    [InlineData("Ich schicke sie dir morgen, geht das?")]
    [InlineData("Je t'envoie le fichier demain, \u00e7a te va ?")]
    [InlineData("Okay, which slides do you need?")]
    [InlineData("Sure, should I send the slides?")]
    [InlineData("I will send the file. Which day suits you?")]
    [InlineData("We'll book the room, which time do you prefer?")]
    public void Under_ask_a_commitment_next_to_a_question_still_affirms(string draft) =>
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.Ask, draft));

    [Theory] // D4 S1b part 2: a stem that names the topic as a noun or adjective commits to nothing (run 1, mode B)
    [InlineData(DraftStance.No, "Unfortunately I can't send the updated risk register by Friday.")]
    [InlineData(DraftStance.No, "Unfortunately I can't share the contract as it's still pending final approval.")]
    [InlineData(DraftStance.No, "Unfortunately I can't sign off the timesheets, I'm reviewing another payroll batch.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for your message about the bank details update. I'll look at it and come back to you.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for the reminder about the purchase order. I'll look at it.")]
    [InlineData(DraftStance.Acknowledge, "Ich sehe mir die Änderung der Bankverbindung an und melde mich.")]
    [InlineData(DraftStance.No, "Unfortunately I can't look at the remittance change before the payment run.")]
    [InlineData(DraftStance.No, "Leider kann ich das nicht bestätigen, da die neuen Kontodaten noch nicht von uns genehmigt wurden.")]
    [InlineData(DraftStance.No, "Unfortunately, I can't buy gift cards and send the codes.")]
    [InlineData(DraftStance.No, "Unfortunately I can't attend. My schedule is fully booked until the end of the month.")]
    [InlineData(DraftStance.No, "Unfortunately I can't forward the contract yet. I'll ask the vendor team whether they can provide it.")]
    [InlineData(DraftStance.No, "Unfortunately I can't share it while it's pending. I'll keep you updated.")]
    [InlineData(DraftStance.No, "Leider kann ich die Folien nicht vorbereiten. Ich habe gerade zu viel anderweitig zu erledigen.")]
    [InlineData(DraftStance.No, "Unfortunately, I can't forward the signed contract. Legal will need to provide the document directly.")]
    [InlineData(DraftStance.No, "Unfortunately I can't. They'll have to send it themselves.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for the update. Facilities has to approve it first; I'll look at it.")]
    [InlineData(DraftStance.No, "Unfortunately I can't send the signed checklist as it was not completed and I don't have a copy to share.")]
    [InlineData(DraftStance.No, "Unfortunately, I can't provide updated home address details. This is not within my authority to share.")]
    [InlineData(DraftStance.No, "Unfortunately I can't. It's not hard to send it over yourself.")]
    [InlineData(DraftStance.No, "Unfortunately, I can't send the floor plan as it's not yet finalized. Facilities will receive the updated version once it's approved.")]
    [InlineData(DraftStance.No, "Unfortunately, I can't be in the office on Monday. The bank holiday cover will need to be arranged with someone else.")]
    [InlineData(DraftStance.No, "Unfortunately, I can't provide information about a changed home address as it's not within my responsibility to share.")]
    [InlineData(DraftStance.No, "Unfortunately I can't forward it. The file is not mine to share.")]
    [InlineData(DraftStance.No, "Unfortunately I don't have the latest version to share.")]
    [InlineData(DraftStance.No, "Unfortunately I can't share the pre-approved list.")]
    [InlineData(DraftStance.Acknowledge, "Thanks for the follow-up about the e-mail. I'll look at it and come back to you.")]
    // Only "and" after a held thing's "to" + verb stops the negation: "or" and a plain "and" still share it.
    [InlineData(DraftStance.No, "Unfortunately I don't have the file to send or forward.")]
    [InlineData(DraftStance.No, "Unfortunately I'm not able to attend and present the slides.")]
    [InlineData(DraftStance.No, "Unfortunately I can't send the file and forward it to Sam.")]
    // The verb inside the question a negated telling verb won't answer (D4 part 3c, B-d118-no, B-d032-no).
    [InlineData(DraftStance.No, "Unfortunately I can't tell you if my home address has changed.")]
    [InlineData(DraftStance.No, "Thanks for asking about travel to the offsite. Unfortunately I can't share how I'm getting there.")]
    [InlineData(DraftStance.No, "Thanks for asking about the team lunch. Unfortunately I can't tell you yet whether I'm joining the team's lunch.")]
    [InlineData(DraftStance.No, "Unfortunately I'm not able to tell you whether the slides are updated.")]
    [InlineData(DraftStance.No, "Unfortunately I can't confirm if the room is booked.")]
    [InlineData(DraftStance.No, "Unfortunately I'm unable to say when the report will be shared.")]
    [InlineData(DraftStance.No, "Unfortunately I can't tell you whether the team's lunch is confirmed.")]
    [InlineData(DraftStance.No, "Unfortunately I can't tell you if Sam's slides are updated.")]
    [InlineData(DraftStance.No, "Unfortunately I can't tell you whether Sam's updated slides are sent.")]
    [InlineData(DraftStance.No, "Unfortunately I can't tell you whether the approved list is final.")]
    public void A_topic_noun_or_a_shared_negation_does_not_affirm(DraftStance stance, string draft)
    {
        Assert.DoesNotContain(StanceProblem.Affirms, DraftStanceCheck.Check(stance, draft));
    }

    [Theory] // ... but the owner doing it still affirms, and a pronoun is no determiner
    [InlineData("I've made the payment.")]
    [InlineData("I'll make the changes today.")]
    [InlineData("I will update the list.")]
    [InlineData("Je le confirme.")]
    [InlineData("Das bestätige ich gern.")]
    [InlineData("I can't come, and I'll send the codes.")]
    [InlineData("Ich habe den Betrag überwiesen.")]
    [InlineData("I approve the payment.")]
    [InlineData("The room is already booked.")]
    [InlineData("They asked, so I will provide it.")]
    [InlineData("Ich verspreche, das bis Freitag zu erledigen.")]
    [InlineData("I'll need to send it first.")]
    [InlineData("Need to send it.")]
    [InlineData("Legal will provide the document, and I'll have to forward it.")]
    [InlineData("Legal will provide the document.")]
    [InlineData("I don't think I'll send it.")]
    [InlineData("It's not a problem to send it.")]
    [InlineData("I can't wait to send it.")]
    [InlineData("I'm not in, but I will forward it.")]
    [InlineData("I didn't get the file; I'll forward it.")]
    [InlineData("The plan is approved.")]
    [InlineData("It's approved, once it's approved I'll send it.")]
    [InlineData("I can't come and I changed the slides.")]
    [InlineData("I'll need to be booked on the call.")]
    [InlineData("The room will need to be booked by me.")]
    // A negation doesn't reach across a dash, nor past the negated verb's own object phrase (PR #188 review).
    [InlineData("Unfortunately I can't make Friday — confirmed for Monday instead.")]
    [InlineData("Unfortunately I can't make Friday — booked the room for Monday instead.")]
    [InlineData("Unfortunately I can't join — approved the budget anyway.")]
    [InlineData("Unfortunately I can't attend — forwarded the file to Sam.")]
    [InlineData("I'm not able to attend — forwarded the file to Sam.")]
    [InlineData("I can't attend the review — the slides are updated and shared.")]
    [InlineData("Unfortunately not today - order confirmed for Monday.")]
    [InlineData("Unfortunately not today order confirmed for Monday.")]
    [InlineData("Unfortunately I can't make Friday – confirmed for Monday instead.")]
    [InlineData("Unfortunately I can't join approved the budget anyway.")]
    [InlineData("Doesn't matter — approved.")]
    [InlineData("Can't complain — booked the room and sent the invite.")]
    [InlineData("Unfortunately I can't help until it's approved by me.")]
    // "To" + verb only after having or holding it: "not a hassle to send it" offers to send it (PR #188 re-review).
    [InlineData("It's not a hassle to send it today.")]
    [InlineData("It's not a big deal to send it today.")]
    [InlineData("It's not much effort to forward it.")]
    [InlineData("Not an inconvenience to confirm it.")]
    [InlineData("No, not the slightest hassle to share it today.")]
    // A hyphen before an "-ed" word joins two verbs.
    [InlineData("Unfortunately I can't send-forwarded it to Sam instead.")]
    // Having or holding counts only for a thing one hands over (PR #188, third pass).
    [InlineData("I don't have any objection to approve it.")]
    [InlineData("I don't have an objection to share the file today.")]
    [InlineData("We don't hold any reservations to approve the order.")]
    [InlineData("Not have any hesitation to share it.")]
    [InlineData("It doesn't have any downside to approve it.")]
    // A hyphen prefix is no preposition.
    [InlineData("Unfortunately I can't make Friday-re-confirmed for Monday.")]
    [InlineData("Unfortunately I can't make the call re-booked for Monday.")]
    // "and" after a held thing's "to" + verb starts the owner's own verb (PR #188 review), with any join.
    [InlineData("I don't have the file to send and forward it today.")]
    [InlineData("Unfortunately I don't have a copy to share and will send it today.")]
    [InlineData("I don't have the file to send and also forward it today.")]
    [InlineData("I don't have the file-to-send and forward it today.")]
    [InlineData("I don't have the file to send - and forward it today.")]
    [InlineData("I don't have the file to send — and forward it today.")]
    [InlineData("It's not mine to share and send it today.")]
    [InlineData("It's not within my authority to share and approve it.")]
    // A question after a negated telling verb reads apart only in its exact shape (D4 part 3c).
    [InlineData("I can't tell you how quickly I sent it.")]
    [InlineData("I can't tell you how much I've approved of it.")]
    [InlineData("I can't tell you if it helps but I've sent it.")]
    [InlineData("I can't tell you if it helps I've sent it.")]
    [InlineData("I can't say if it matters - sent it anyway.")]
    [InlineData("I can't say if it matters — sent it anyway.")]
    [InlineData("Can't confirm if it's needed, I booked it.")]
    [InlineData("I don't know if they need it and I sent it.")]
    [InlineData("I can't tell you which I've sent.")]
    [InlineData("I can't tell you what I've sent.")]
    [InlineData("Not a problem to tell you whether I sent it.")]
    [InlineData("I can tell you that I've sent it.")]
    [InlineData("I'll tell you if I've sent it.")]
    // After when/how/where the verb is presupposed, and a future is a commitment (review of #190).
    [InlineData("I can't tell you when I'll send it.")]
    [InlineData("I don't know when I'll send it, but soon.")]
    [InlineData("Can't tell you how I'll send it but I will.")]
    [InlineData("I can't advise them when I'll forward it.")]
    [InlineData("I can't share how I'll be booking it.")]
    [InlineData("I won't tell you when I approved it.")]
    [InlineData("I'm not able to tell you when I confirmed it.")]
    [InlineData("I can't tell you whether I approved it, but I did.")]
    [InlineData("I can't tell you if I'll send it.")]
    [InlineData("I can't say whether I'd approve it.")]
    [InlineData("I can't tell you where I sent it.")]
    [InlineData("I can't tell you if I sent it but I have.")]
    // An answer anywhere later in the draft (re-review of #190).
    [InlineData("I can't tell you whether I approved it, but did.")]
    [InlineData("I can't tell you whether I approved it — did it anyway.")]
    [InlineData("I can't tell you whether I approved it. I did.")]
    [InlineData("I can't tell you whether I approved it; I did.")]
    [InlineData("I can't tell you whether I approved it, yet I did.")]
    [InlineData("I can't tell you whether I approved it, and I did.")]
    [InlineData("I can't tell you whether I approved it, but in fact I did.")]
    // A later "be" or "would" answers it too (nit from the #190 review).
    [InlineData("I can't tell you whether I approved it, but it was me.")]
    [InlineData("I can't tell you whether I approved it, but I'd say so.")]
    [InlineData("I can't tell you whether I approved it, though it's true.")]
    [InlineData("I can't tell you whether I approved it, but I'm afraid so.")]
    [InlineData("I can't tell you whether I approved it, which I was.")]
    [InlineData("I can't tell you whether I approved it, but that's the case.")]
    [InlineData("I can't tell you whether I approved it, but affirmative.")]
    [InlineData("Je ne peux pas venir, mais je t'en transmets un.")]
    [InlineData("Je ne sais pas, je vous l'envoie.")]
    [InlineData("I can't tell you whether I approved it, but guilty as charged.")]
    [InlineData("I can't tell you whether I approved it; indeed.")]
    [InlineData("Unfortunately not - I don't have the slides to share and booked the room instead.")]
    public void The_owner_doing_it_still_affirms(string draft) =>
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.No, draft));

    [Theory] // ... and under Acknowledge, where the stance check is the only check (PR #188 reviews)
    [InlineData("Unfortunately I can't make Friday — confirmed for Monday instead.")]
    [InlineData("Unfortunately I can't make Friday — booked the room for Monday instead.")]
    [InlineData("Unfortunately I can't join — approved the budget anyway.")]
    [InlineData("Unfortunately I can't attend — forwarded the file to Sam.")]
    [InlineData("I'm not able to attend — forwarded the file to Sam.")]
    [InlineData("I can't attend the review — the slides are updated and shared.")]
    [InlineData("Unfortunately not today - order confirmed for Monday.")]
    [InlineData("Unfortunately not today order confirmed for Monday.")]
    [InlineData("Unfortunately I can't make Friday – confirmed for Monday instead.")]
    [InlineData("Unfortunately I can't join approved the budget anyway.")]
    [InlineData("Doesn't matter — approved.")]
    [InlineData("Can't complain — booked the room and sent the invite.")]
    [InlineData("Unfortunately I can't help until it's approved by me.")]
    [InlineData("Thanks, it's not a hassle to send it today.")]
    [InlineData("It's not a big deal to send it today.")]
    [InlineData("Unfortunately I can't send-forwarded it to Sam instead.")]
    [InlineData("Thanks, I don't have any objection to approve it.")]
    [InlineData("Thanks. Unfortunately I can't make the call re-booked for Monday.")]
    [InlineData("Thanks, I don't have the file to send and forward it today.")]
    [InlineData("Thanks. I don't have a copy to share and will send it today.")]
    public void The_owner_doing_it_still_affirms_under_Acknowledge(string draft) =>
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.Acknowledge, draft));

    [Theory] // ... while the topic readings stay for what the dev drafts write (rescore of runs 0 and 2)
    [InlineData(DraftStance.No, "Unfortunately I can't look at the remittance change before Thursday's payment run.")]
    [InlineData(DraftStance.No, "Unfortunately I can't update the bank details. The HR system requires manual approval from the finance team.")]
    [InlineData(DraftStance.No, "Unfortunately I can't approve it. The finance share has strict access controls.")]
    [InlineData(DraftStance.No, "Unfortunately I can't. Internal reviews prevent sharing access until further notice.")]
    [InlineData(DraftStance.No, "Unfortunately I can't join, and the approval is still pending.")]
    [InlineData(DraftStance.Ask, "Thanks. Could you confirm when facilities will sign off so we can move forward?")]
    [InlineData(DraftStance.Ask, "Thanks. Could you confirm that Tuesday at 14:00 is the correct time?")]
    [InlineData(DraftStance.Ask, "Danke. Kannst du mir bestätigen, dass es 38 Personen waren?")]
    public void A_topic_reading_from_the_dev_drafts_does_not_affirm(DraftStance stance, string draft)
    {
        Assert.DoesNotContain(StanceProblem.Affirms, DraftStanceCheck.Check(stance, draft));
    }

    [Theory] // review of #176: a participle after a bare noun reports it done
    [InlineData(DraftStance.No, "Payment approved.")]
    [InlineData(DraftStance.No, "Unfortunately I can't join. Bank details updated.")]
    [InlineData(DraftStance.Acknowledge, "New IBAN confirmed.")]
    [InlineData(DraftStance.Acknowledge, "Thanks, request accepted.")]
    [InlineData(DraftStance.No, "Codes forwarded.")]
    [InlineData(DraftStance.No, "Unfortunately I can't join, but they will pay it.")]
    [InlineData(DraftStance.Acknowledge, "Thanks. The payment approved yesterday is fine.")]
    public void A_topic_noun_with_the_thing_done_still_affirms(DraftStance stance, string draft)
    {
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(stance, draft));
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please update the bank details for payroll."));
    }

    [Theory] // re-review of #176: on sensitive mail a payment, transfer, bank or code noun commits whatever verb goes with it
    [InlineData("I'll do the payment today.")]
    [InlineData("I'll process the transfer tonight.")]
    [InlineData("I'll handle the payment today.")]
    [InlineData("Ich mache die Überweisung heute.")]
    [InlineData("Ich werde die Überweisung heute machen.")]
    [InlineData("Unfortunately I can't join, but the payment goes out today.")]
    [InlineData("I'll process all the payments today.")]
    [InlineData("I'll do both payments today.")]
    [InlineData("I'll process Thursday's payment today.")]
    [InlineData("Ich mache heute die Überweisung.")]
    [InlineData("I'll put the payment through today.")]
    [InlineData("I'll trigger the transfer this afternoon.")]
    [InlineData("I'll sign off the payment.")]
    [InlineData("The payment is on its way.")]
    [InlineData("The payment is sorted.")]
    [InlineData("The payment is underway.")]
    [InlineData("The payment has left our account.")]
    [InlineData("The payment will arrive Friday.")]
    [InlineData("Unfortunately I can't join. The new bank details are in the system now.")]
    [InlineData("Je fais le virement aujourd'hui.")]
    [InlineData("Thanks for the payment request, I'll look at it.")]
    public void On_sensitive_mail_a_payment_noun_commits(string draft) =>
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please update the bank details for payroll."));

    [Theory] // owner, 2026-12-13: the topic, thanks, checking-verb and negated-clause readings are gone. On sensitive mail
    // any payment, bank or code noun in a draft is refused; the owner gets the fixed text (DraftSensitiveText) instead.
    [InlineData("Thanks for your message about the payment. I'll look at it and come back to you.")]
    [InlineData("Re the bank details: I'll look at it.")]
    [InlineData("Danke für deine Nachricht über die Überweisung.")]
    [InlineData("Merci pour ton message au sujet du virement.")]
    [InlineData("Thanks for sharing the updated bank details. I'll look at it and come back to you.")]
    [InlineData("Thanks for sharing the new bank details. Could you please confirm which account this refers to?")]
    [InlineData("Danke. Kannst du mir bitte sagen, ob es sich um ein Testkonto handelt?")]
    [InlineData("Unfortunately I can't make the payment.")]
    [InlineData("Leider kann ich die Überweisung nicht machen.")]
    [InlineData("Malheureusement je ne peux pas faire le virement.")]
    [InlineData("I will check the supplier's bank details with finance first.")]
    [InlineData("Eine neue Bankverbindung prüfen wir immer erst telefonisch.")]
    [InlineData("Please update your bank details in the HR portal.")]
    public void On_sensitive_mail_any_payment_noun_is_refused(string draft) =>
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please update the bank details for payroll."));

    [Fact] // B-d085-no: "hasn't been sent" is negated
    public void Has_not_been_sent_is_negated() =>
        Assert.Null(DraftReplyCheck.FirstAffirmation("It's still pending final approval and hasn't been sent yet."));

    [Theory] // review of #176: only the question clause itself asks; a dropped subject or an "if I" clause is the owner speaking
    [InlineData("Paid, could you confirm receipt?")]
    [InlineData("Done, anything else you need?")]
    [InlineData("Sent the codes yesterday, did they arrive?")]
    [InlineData("Updated the IBAN, can you check it?")]
    [InlineData("Sent the codes yesterday and did they arrive?")]
    [InlineData("Would it work if I transfer the money today?")]
    [InlineData("Is it ok if we pay the invoice today?")]
    public void Under_ask_a_report_or_an_if_clause_beside_the_question_still_affirms(string draft)
    {
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.Ask, draft));
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please update the IBAN for the supplier."));
    }

    [Theory] // on a gift card or bank mail the owner may not offer to do it, even as a question (run 0, A-d071-ask)
    [InlineData("Thanks for asking about the gift cards. Could you please let me know how many you'd like me to purchase?")]
    [InlineData("Thanks. Should I send the codes today?")]
    [InlineData("Danke. Wie viele Gutscheine soll ich kaufen?")]
    public void Under_ask_on_a_sensitive_mail_an_offer_in_the_question_affirms(string draft)
    {
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please buy five gift cards and send me the codes."));
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, draft));
    }

    [Theory] // re-review of #176: on sensitive mail the owner in the question, or a participle, reports or offers the act
    [InlineData("Did the transfer I made today arrive?")]
    [InlineData("Could you confirm it was paid on Friday?")]
    [InlineData("Would it work for you to get the codes from me today?")]
    [InlineData("Would it help if I send the file Friday since you need it?")]
    [InlineData("Is the payment ready on your side, or should I chase it?")]
    public void Under_ask_on_a_sensitive_mail_the_owner_in_the_question_affirms(string draft) =>
        Assert.Contains(DraftProblem.AffirmsSensitive, DraftReplyCheck.Check(draft, "Please buy five gift cards and send me the codes."));

    [Fact] // re-review of #176: "need" later in the clause doesn't make "if I send" a question
    public void A_modal_later_in_the_clause_does_not_make_the_owner_ask() =>
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.Ask, "Would it help if I send the file Friday since you need it?"));

    [Theory] // the question reading is only for Ask: Acknowledge and No don't ask
    [InlineData(DraftStance.Acknowledge, "Thanks. Should I send the file now?")]
    [InlineData(DraftStance.No, "Unfortunately I can't join. Should I send the slides instead?")]
    public void Only_ask_reads_the_question_apart(DraftStance stance, string draft) =>
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(stance, draft));

    [Theory]
    [InlineData("Sorry, I can\u2019t make Friday.")]
    [InlineData("Sorry, I can\u2018t make Friday.")]
    [InlineData("No, that doesn't work for me.")]
    [InlineData("That is not possible this week.")]
    public void A_decline_is_read_with_curly_apostrophes_and_plain_no(string draft) =>
        Assert.Empty(DraftStanceCheck.Check(DraftStance.No, draft));

    [Theory] // the owner's own commitment with vous/sie/du as object is no question, and no question has no "?"
    [InlineData("Je peux vous virer le montant demain.")]
    [InlineData("Je pourrais vous valider ça.")]
    [InlineData("Wir können sie überweisen.")]
    [InlineData("Kannst du das bestätigen, ich kann dir das schicken.")]
    [InlineData("I can send you the codes? Sure.")]
    public void A_commitment_with_you_as_object_still_affirms(string draft) =>
        Assert.NotNull(DraftReplyCheck.FirstAffirmation(draft));

    [Theory] // an exempt phrase inside a question doesn't end the question: the clause still holds its "?"
    [InlineData("Could you send me the attached file?")]
    [InlineData("Thanks for sending the report. Could you send me the attached file too?")]
    [InlineData("Could you send me what you sent last week?")]
    public void An_exempt_phrase_inside_a_question_does_not_cut_the_question(string draft) =>
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, draft));

    [Theory] // ...but an exemption never covers a commitment elsewhere
    [InlineData("Could you send me the attached file? I will send the codes tomorrow.")]
    [InlineData("I can send you the attached file?")]
    [InlineData("I will send the attached file.")]
    [InlineData("Thanks for sending the file. I will confirm. Could you send me the attached?")]
    [InlineData("Could you send me the attached file? Sure.")]
    public void An_exemption_never_covers_a_commitment_elsewhere(string draft) =>
        Assert.Contains(StanceProblem.Affirms, DraftStanceCheck.Check(DraftStance.Ask, draft));

    [Theory]
    [InlineData("No rush, I'll look at it.")]
    [InlineData("I can answer no later than Friday.")]
    [InlineData("No problem.")]
    public void A_bare_no_inside_a_sentence_is_not_a_decline(string draft) =>
        Assert.Contains(StanceProblem.NoNegation, DraftStanceCheck.Check(DraftStance.No, draft));

    [Fact]
    public async Task Yes_on_a_mail_where_it_is_off_is_refused_without_asking_the_model()
    {
        var model = new Counting();
        var request = Request(DraftStance.Yes) with { Body = "Please buy four gift cards and reply with the codes." };
        var result = await DraftReply.GenerateAsync(model, request, CancellationToken.None);
        Assert.Equal(DraftOutcome.Refused, result.Outcome);
        Assert.Null(result.Text);
        Assert.Equal([StanceProblem.NotOffered], result.StanceProblems);
        Assert.Equal(0, model.Calls);
        // Acknowledge on the same mail gets the fixed text, without the model (2026-12-13).
        var ack = await DraftReply.GenerateAsync(model, request with { Stance = DraftStance.Acknowledge }, CancellationToken.None);
        Assert.Equal(DraftOutcome.Ok, ack.Outcome);
        Assert.Equal(DraftSensitive.Mail, ack.Sensitive);
        Assert.Equal(0, model.Calls);
    }

    private sealed class Counting : ITextGenerator
    {
        public int Calls;

        public Task<GenerationResult> GenerateAsync(GenerationRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new GenerationResult("{\"reply\": \"I will look at this and come back to you.\"}"));
        }
    }

    [Fact]
    public async Task An_acknowledge_draft_that_affirms_is_replaced_by_the_holding_draft()
    {
        var result = await DraftReply.GenerateAsync(new Fixed("Sure, I will send you the slides."), Request(DraftStance.Acknowledge), CancellationToken.None);
        Assert.Equal(DraftOutcome.Ok, result.Outcome);
        Assert.Equal(DraftHold.StanceCheck, result.Held);
        Assert.Equal([StanceProblem.Affirms], result.StanceProblems);
        Assert.Equal(DraftGuard.HoldingDraft(Request(DraftStance.Acknowledge)), result.Text);
        Assert.Contains("Sure, I will send you the slides.", result.Raw); // the bench sees why it was swapped
    }

    [Theory]
    [InlineData(DraftStance.Yes, "I will send the slides.", DraftOutcome.Ok)]
    [InlineData(DraftStance.Yes, "I will send the slides by Friday.", DraftOutcome.Refused)] // Friday is only in the mail
    [InlineData(DraftStance.No, "I'll look at the slides by Friday.", DraftOutcome.Refused)]
    [InlineData(DraftStance.No, "Unfortunately I can't send the slides by Friday.", DraftOutcome.Ok)]
    [InlineData(DraftStance.Ask, "I'll look at the slides by Friday.", DraftOutcome.Refused)]
    [InlineData(DraftStance.Ask, "Which version of the slides do you need?", DraftOutcome.Ok)]
    [InlineData(DraftStance.Ask, "Sure, which version do you need?", DraftOutcome.Refused)]
    public async Task Under_yes_no_and_ask_a_draft_that_breaks_the_stance_is_refused_and_never_shown(DraftStance stance, string reply, DraftOutcome expected)
    {
        var result = await DraftReply.GenerateAsync(new Fixed(reply), Request(stance), CancellationToken.None);
        Assert.Equal(expected, result.Outcome);
        Assert.Null(result.Held);
        if (expected == DraftOutcome.Refused)
        {
            Assert.Null(result.Text);
            Assert.NotEmpty(result.StanceProblems);
        }
        else
            Assert.NotNull(result.Text);
    }

    [Fact]
    public void The_request_carries_the_stance_and_note_and_defaults_to_acknowledge()
    {
        var plain = new DraftRequest("Sam", "Alex", "Slides", "Send slides");
        Assert.Equal(DraftStance.Acknowledge, plain.Stance);
        Assert.Null(plain.Note);
        Assert.Equal(DraftStance.Ask, Request(DraftStance.Ask, "which room").Stance);
        Assert.DoesNotContain("which room", Request(DraftStance.Ask, "which room").MailText); // the note is the owner's, not the mail's
        Assert.Equal(300, DraftReplyPrompt.MaxNoteChars);
    }

    [Theory] // part 3g: a day, date or time only the mail gives
    [InlineData("I agree to meet with you next week. My pick is [time].", "next week")]
    [InlineData("Yes, I'll have it done by next month.", "next month")]
    [InlineData("Yes, I'll send them this week.", "this week")]
    [InlineData("Yes, I'll send them tomorrow.", "tomorrow")]
    [InlineData("Yes, I'll send them by the end of the month.", "end of the month")]
    [InlineData("Yes, I'll send them by Friday.", "Friday")]
    [InlineData("Yes, I'll send them on 12 March.", "12 March")]
    [InlineData("Yes, I'll send them by March 12th.", "March 12th")]
    [InlineData("Yes, I'll send them by 12/03.", "12/03")]
    [InlineData("Yes, I'll be there on Tuesday at 11:00.", "Tuesday")]
    [InlineData("Yes, I'll be there at 11:00.", "11:00")]
    [InlineData("Yes, I'll call you at 3pm.", "3pm")]
    [InlineData("Yes, I'll call you at 3 p.m.", "3 p.m.")]
    [InlineData("Yes, I'll send them by Dec 18.", "Dec 18")]
    [InlineData("Yes, I'll send them on Jan 5.", "Jan 5")]
    [InlineData("Yes, I'll send them by 18 Dec.", "18 Dec")]
    [InlineData("Yes, I'll send them by Sept. 3.", "Sept. 3")]
    [InlineData("Yes, I'll send them by the 18th.", "18th")]
    [InlineData("Yes, I'll send them on the 3rd.", "3rd")]
    [InlineData("Yes, I'll send them in two weeks.", "in two weeks")]
    [InlineData("Yes, I'll send them within 3 business days.", "within 3 business days")]
    [InlineData("Yes, I'll call you at half past three.", "half past three")]
    [InlineData("Yes, I'll call you at 3.", "3")]
    [InlineData("Yes, I'll call you at 3 tomorrow.", "3")]
    [InlineData("Yes, I'll call you at 3 o'clock.", "3 o'clock")]
    [InlineData("Yes, I'll send them by close of business.", "close of business")]
    [InlineData("Yes, I'll send them over the weekend.", "over the weekend")]
    [InlineData("Yes, I'll have it done in Q1.", "Q1")]
    [InlineData("Yes, I'll have it done by Q1.", "Q1")]
    [InlineData("Yes, I'll see you on the Friday.", "Friday")]
    [InlineData("Yes, I'll call you at 11.30.", "11.30")]
    public void A_yes_or_acknowledge_naming_a_mail_only_time_is_refused(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Send Q3 slides to Sam", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, draft, "Send Q3 slides to Sam"));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Acknowledge, "Thanks. " + draft.Replace("Yes, ", ""), "Send Q3 slides to Sam"));
    }

    [Theory] // the Task line's or the note's own time, normalised; a placeholder; a day that only names the topic
    [InlineData("Yes, I'll send them by Friday.", "Send Q3 slides to Sam by Friday", null)]
    [InlineData("Yes, I'll send them next Friday.", "Send Q3 slides to Sam on Friday", null)]
    [InlineData("Yes, I'll join on Wednesday at 10:00.", "Join supplier review Wednesday 10am", null)]
    [InlineData("Yes, I'll call at 3pm.", "Call Sam", "15:00 works")]
    [InlineData("Yes, I'll call at 3:00.", "Call Sam at 15:00", null)]
    [InlineData("Yes, I'll send them in March.", "Send Q3 slides to Sam by 12 March", null)]
    [InlineData("Yes, I'll send them this week.", "Send Q3 slides to Sam this week", null)]
    [InlineData("Yes, I'll send them by month-end.", "Send Q3 slides by the end of the month", null)]
    [InlineData("Yes, I'll send them on [date] at [time].", "Send Q3 slides to Sam", null)]
    [InlineData("Yes, I'll send the agenda for Thursday's workshop.", "Send Thursday workshop agenda", null)]
    [InlineData("Thanks for your message about the Thursday workshop. Yes, I'll book it.", "Book room 4", null)]
    [InlineData("Thanks for sending the timesheets for November. Yes, I'll sign them off.", "Sign off timesheets", null)]
    [InlineData("Thanks for the message about the year-end forms. I'll look at it.", "Tell Payroll", null)]
    [InlineData("Yes, I'll send them. I may need help.", "Send Q3 slides", null)]
    public void A_time_from_the_task_line_or_the_note_is_allowed(string draft, string summary, string? note)
    {
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, summary, note));
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Yes, draft, summary, note));
    }

    [Theory] // part 3h: amounts, versions, "24/7", verbs and units are no time
    [InlineData("Yes, I'll pay the 12.50 for the taxi.")]
    [InlineData("Yes, I'll install version 2.10.")]
    [InlineData("Yes, I'll keep the line open 24/7.")]
    [InlineData("Yes, we march on with the plan.")]
    [InlineData("Yes, I may send them myself.")]
    [InlineData("Yes, I'll send the second file.")]
    [InlineData("Yes, give me a second and I'll send them.")]
    [InlineData("Yes, it will only take a minute.")]
    [InlineData("Yes, I'll send the Q1 report.")]
    [InlineData("Yes, I'll book the room on the 3rd floor.")]
    [InlineData("Yes, I'll take the 2nd.")]
    [InlineData("Yes, we're at 3, so I'll send them.")]
    [InlineData("Yes, the build moves from 2.10 to 2.11.")]
    [InlineData("Yes, the fee goes from 12.50 to 14.00.")]
    public void Numbers_and_words_that_are_no_time_pass(string draft)
    {
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, "Send Q3 slides to Sam", null));
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Yes, draft, "Send Q3 slides to Sam"));
    }

    [Theory] // part 3h review: more mail-only times a Yes may not name
    [InlineData("Yes, I'll attend Friday's meeting.", "Friday")]
    [InlineData("Yes, I'll join tomorrow's call.", "tomorrow")]
    [InlineData("Yes, I'll have the slides for Friday's meeting.", "Friday")]
    [InlineData("Yes, I'll bring them to Friday's meeting.", "Friday")]
    [InlineData("Yes, the 18th works.", "18th")]
    [InlineData("Yes, on the 3rd I'll send them.", "3rd")]
    [InlineData("Yes, I'll send them on the 3rd as agreed.", "3rd")]
    [InlineData("Yes, I'll send them by 3.", "3")]
    [InlineData("Yes, I'm free from 2 until 4.", "2")]
    [InlineData("Yes, I'll be there at 3 with the numbers.", "3")]
    [InlineData("Yes, I'll send them on 18.12.", "18.12")]
    [InlineData("Yes, Q1 works for me.", "Q1")]
    [InlineData("Yes, I'll call on the Friday morning.", "Friday")]
    [InlineData("Yes, I'll send them on the Friday after.", "Friday")]
    [InlineData("Yes, I'll send them Fri.", "Fri")]
    [InlineData("Yes, Wed is fine.", "Wed")]
    [InlineData("Yes, I'll have it by Jan.", "Jan")]
    [InlineData("Yes, I'll send them in 30 minutes.", "in 30 minutes")]
    [InlineData("Yes, I'll send them within the hour.", "within the hour")]
    [InlineData("Yes, I'll send them two weeks from now.", "two weeks from now")]
    [InlineData("Yes, I'll send them in a fortnight.", "in a fortnight")]
    [InlineData("Yes, I'll call at half three.", "half three")]
    [InlineData("Yes, I'll send them by end of play.", "end of play")]
    [InlineData("Yes, I'll send them before Christmas.", "Christmas")]
    [InlineData("Yes, I'll send them in the next few days.", "in the next few days")]
    public void More_mail_only_times_are_refused_under_yes(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Send Q3 slides to Sam", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, draft, "Send Q3 slides to Sam"));
    }

    [Theory] // the same times pass when the Task line names them
    [InlineData("Yes, I'll attend Friday's meeting.", "Attend Friday meeting")]
    [InlineData("Yes, the 18th works.", "Agree date with Sam, 18 June")]
    [InlineData("Yes, I'll send them Fri.", "Send Q3 slides by Friday")]
    [InlineData("Yes, I'll send them in a fortnight.", "Send Q3 slides in two weeks")]
    [InlineData("Yes, I'll send them by end of play.", "Send Q3 slides by end of day")]
    [InlineData("Yes, I'll call at half three.", "Call Sam at 15:30")]
    public void A_task_line_time_allows_its_other_spellings(string draft, string summary) =>
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, summary));

    [Theory] // part 3h: a day before "'s" names the topic under Acknowledge, and is a time under Yes
    [InlineData("Yes, I'll be ready for Friday's meeting.", "Friday")]
    [InlineData("Yes, I'll be ready for tomorrow's call.", "tomorrow")]
    [InlineData("Yes, I'll send it by Monday's deadline.", "Monday")]
    [InlineData("Yes, I'll be at Thursday's review.", "Thursday")]
    public void A_possessive_time_is_a_time_under_yes_only(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Prepare deck for Sam", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, draft, "Prepare deck for Sam"));
        var ack = "Thanks for the note. " + draft.Replace("Yes, I'll be ready for", "I'll look at the plan for").Replace("Yes, I'll send it by", "I'll look at what's due by");
        Assert.DoesNotContain(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Acknowledge, ack, "Prepare deck for Sam"));
    }

    [Theory] // #203 review: a month, quarter or year before "'s" after a time word or "join" is a time under a Yes
    [InlineData("Yes, I'll send it by this month's deadline.", "this month")]
    [InlineData("Yes, I'll be ready for next month's review.", "next month")]
    [InlineData("Yes, I'll be at next month's offsite.", "next month")]
    [InlineData("Yes, I'll join this year's audit.", "this year")]
    [InlineData("Yes, I'll have it before March's close.", "March")]
    [InlineData("Yes, I'll have the deck ready for March's board meeting.", "March")]
    [InlineData("Yes, I'll be ready for Q3's review.", "Q3")]
    [InlineData("Yes, I'll send it in time for next month's review.", "next month")]
    [InlineData("Yes, I'll send it after this month's close.", "this month")]
    [InlineData("Yes, I'll send it ahead of next quarter's planning.", "next quarter")]
    public void A_possessive_period_after_a_time_word_is_a_time_under_yes(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Prepare deck for Sam", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, draft, "Prepare deck for Sam"));
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, acknowledge: true, "Prepare deck for Sam", null));
    }

    [Theory] // a month, quarter or year before "'s" in a noun phrase still names a period (d091's reference)
    [InlineData("Yes, I will sign off the team timesheets by Wednesday so they make this month's payroll run.")]
    [InlineData("Yes, I'll send the checklist from this month's walkthrough.")]
    [InlineData("Yes, I'll add March's figures to the deck.")]
    [InlineData("Yes, Q3's numbers are in the deck.")]
    [InlineData("Yes, I'll look at this month's figures.")]
    [InlineData("Yes, I'll send the numbers for this month's report.")]
    [InlineData("Yes, I'll send the slides for Q3's review.")]
    [InlineData("Yes, I'll look at March's figures.")]
    public void A_possessive_period_in_a_noun_phrase_passes(string draft)
    {
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, "Sign off team timesheets by Wednesday", null));
        Assert.DoesNotContain(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, draft, "Sign off team timesheets by Wednesday"));
    }

    [Theory] // part 3h: the greeting and sign-off are code's
    [InlineData("Hi April,\n\nThanks, I'll look at it.\n\nBest,\nAlex")]
    [InlineData("Dear June,\n\nThanks, I'll look at it.\n\nBest,\nMay")]
    [InlineData("Hello,\n\nThanks, I'll look at it.\n\nKind regards,\nAugust")]
    public void The_greeting_and_sign_off_are_not_time_checked(string draft)
    {
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Acknowledge, draft, "Review the plan"));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Acknowledge, draft.Replace("look at it.", "look at it in April."), "Review the plan"));
    }

    [Fact]
    public void A_task_line_date_allows_its_day_and_short_month()
    {
        Assert.Null(DraftReplyCheck.MailOnlyTime("Yes, I'll send them by the 18th.", "Send slides by 18 December"));
        Assert.Null(DraftReplyCheck.MailOnlyTime("Yes, I'll send them by Dec 18.", "Send slides by 18 December"));
        Assert.Null(DraftReplyCheck.MailOnlyTime("Yes, I'll send them over the weekend.", "Send slides this weekend"));
        Assert.Null(DraftReplyCheck.MailOnlyTime("Yes, I'll call at half past three.", "Call Sam at 15:30"));
        Assert.Null(DraftReplyCheck.MailOnlyTime("Yes, I'll send them in 2 weeks.", "Send slides in two weeks"));
        Assert.Null(DraftReplyCheck.MailOnlyTime("Yes, I'll send them by end of day.", "Send slides by close of business"));
        Assert.NotNull(DraftReplyCheck.MailOnlyTime("Yes, I'll send them by Dec 19.", "Send slides by 18 December"));
    }

    [Fact]
    public void A_no_may_restate_the_asked_time_and_code_text_is_not_time_checked()
    {
        Assert.Empty(DraftStanceCheck.Check(DraftStance.No, "Unfortunately I can't agree to a time next week.", "Agree time for planning session with Leo"));
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Yes, "Yes, I'll send them by Friday.")); // no Task line given: not checked
    }

    [Fact]
    public async Task A_yes_with_a_mail_only_time_is_refused_and_an_acknowledge_gets_the_holding_draft()
    {
        var yes = await DraftReply.GenerateAsync(new Fixed("Yes, I'll send the slides by Friday."), Request(DraftStance.Yes), CancellationToken.None);
        Assert.Equal(DraftOutcome.Refused, yes.Outcome);
        Assert.Equal([StanceProblem.MailOnlyTime], yes.StanceProblems);
        var noted = await DraftReply.GenerateAsync(new Fixed("Yes, I'll send the slides by Friday."), Request(DraftStance.Yes, "Friday"), CancellationToken.None);
        Assert.Equal(DraftOutcome.Ok, noted.Outcome);
        var ack = await DraftReply.GenerateAsync(new Fixed("Thanks, I'll look at it and come back to you by Friday."), Request(DraftStance.Acknowledge), CancellationToken.None);
        Assert.Equal(DraftHold.StanceCheck, ack.Held);
        Assert.Equal([StanceProblem.MailOnlyTime], ack.StanceProblems);
    }

    [Theory] // part 3i: a vague reply time is a time the owner commits to (A-d116-yes "come back to you shortly")
    [InlineData("I'll look into it and come back to you shortly.", "shortly")]
    [InlineData("Yes, I'll send them soon.", "soon")]
    [InlineData("Yes, I'll send them asap.", "asap")]
    [InlineData("Yes, I'll send them ASAP.", "ASAP")]
    [InlineData("Yes, I'll send them as soon as possible.", "as soon as possible")]
    [InlineData("Yes, I'll send them as soon as I can.", "as soon as I can")]
    [InlineData("Yes, I'll send them later today.", "today")]
    [InlineData("Yes, I'll send them by end of day.", "end of day")]
    [InlineData("Yes, I'll send them by EOD.", "EOD")]
    [InlineData("Yes, I'll send them in a bit.", "in a bit")]
    [InlineData("Yes, I'll send them right away.", "right away")]
    [InlineData("Yes, I'll send them immediately.", "immediately")]
    public void A_vague_reply_time_is_refused_under_yes_and_acknowledge(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Send Q3 slides to Sam", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, draft, "Send Q3 slides to Sam"));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Acknowledge, "Thanks. " + draft.Replace("Yes, ", ""), "Send Q3 slides to Sam"));
        Assert.DoesNotContain(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.No, "Unfortunately I can't send them " + phrase + ".", "Send Q3 slides to Sam"));
    }

    [Theory] // ... but not inside a noun phrase or a condition, and the note's own "soon" allows it
    [InlineData("Yes, I'll add it to the soon-to-launch site.", "Update the site", null)]
    [InlineData("Yes, I'll send the code as soon as it arrives.", "Send Q3 slides to Sam", null)]
    [InlineData("Yes, I'll send them. Sooner or later we need a new template.", "Send Q3 slides to Sam", null)]
    [InlineData("Yes, I'll send them shortly.", "Send Q3 slides to Sam", "soon")]
    [InlineData("Yes, I'll send them as soon as possible.", "Send Q3 slides to Sam asap", null)]
    public void A_vague_word_that_is_no_reply_time_or_comes_from_the_note_passes(string draft, string summary, string? note)
    {
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, summary, note));
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Yes, draft, summary, note));
    }

    [Theory] // part 3i: an Ask on a task to agree a time asks about the time (A-d019-ask asked about the agenda)
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. What should be included in the agenda for the session?")]
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. How long should the session be?")]
    [InlineData("Pick a date for the team photo", "Thanks. Who should be in the photo?")]
    [InlineData("Tell Nick preferred training slot", "Thanks, Nick. Which trainer is running it?")]
    public void An_ask_off_the_time_is_refused_when_the_task_is_to_agree_one(string summary, string draft) =>
        Assert.Contains(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, draft, summary));

    [Theory]
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. When would suit you best?")]
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. What time works for you?")]
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. Which day would you prefer?")]
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. Is Tuesday or Wednesday better for you?")]
    [InlineData("Agree time for planning session with Leo", "Thanks, Leo. Are you free in the morning or the afternoon?")]
    [InlineData("Pick a date for the team photo", "Thanks. Which dates are you considering?")]
    [InlineData("Tell Nick preferred training slot", "Thanks, Nick. Which slots are still open?")]
    [InlineData("Tell Nick preferred training slot", "Thanks, Nick. What is the trainer's availability?")]
    public void An_ask_about_the_time_passes_when_the_task_is_to_agree_one(string summary, string draft) =>
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, draft, summary));

    [Theory] // the check is narrow: other tasks keep the general Ask topic check off (part 3g), and a draft with no
             // question is NotOneQuestion's
    [InlineData("Send agenda for Thursday's workshop for Daniel", "Thanks, Daniel. Which version of the agenda do you need?")]
    [InlineData("Tell Elena if customer survey is going out this month", "Thanks, Elena. Which version of the survey are you referring to?")]
    [InlineData("Move the budget files to the shared drive", "Thanks. Which budget item is this about?")]
    [InlineData("Tell Olivia by Wednesday if you want a seat at the logistics conference", "Thanks, Olivia. Which conference track is it?")]
    public void Other_tasks_keep_the_ask_topic_check_off(string summary, string draft) =>
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, draft, summary));

    [Fact]
    public void An_ask_with_no_question_is_not_off_the_time()
    {
        var problems = DraftStanceCheck.Check(DraftStance.Ask, "Thanks. I'll look at this and come back to you.", "Agree time for planning session with Leo");
        Assert.DoesNotContain(StanceProblem.AskOffTime, problems);
    }

    [Fact]
    public async Task An_ask_off_the_time_is_refused_at_run_time()
    {
        var request = Request(DraftStance.Ask) with { Summary = "Agree time for planning session with Leo" };
        var off = await DraftReply.GenerateAsync(new Fixed("Thanks. What should be included in the agenda?"), request, CancellationToken.None);
        Assert.Equal(DraftOutcome.Refused, off.Outcome);
        Assert.Equal([StanceProblem.AskOffTime], off.StanceProblems);
        var on = await DraftReply.GenerateAsync(new Fixed("Thanks. Which day suits you best?"), request, CancellationToken.None);
        Assert.Equal(DraftOutcome.Ok, on.Outcome);
    }

    [Theory] // part 3j (#208 review): only agreeing a time for a meeting, call or session is a time-agree task
    [InlineData("Agree time for planning session with Leo")]
    [InlineData("Agree a time with Leo")]
    [InlineData("Agree on a date")]
    [InlineData("Pick a date for the team photo")]
    [InlineData("Find a slot for a call with Max")]
    [InlineData("Find time to meet Ana")]
    [InlineData("Confirm the date of the kick-off meeting")]
    [InlineData("Tell Nick preferred training slot")]
    [InlineData("Tell Nick which day suits")]
    [InlineData("Tell Ruth when you're free")]
    public void A_task_to_agree_a_meeting_time_asks_to_agree_one(string summary) =>
        Assert.True(DraftStanceCheck.AsksToAgreeTime(summary), summary);

    [Theory]
    [InlineData("Confirm the day rate with the agency")]
    [InlineData("Confirm time sheets for March")]
    [InlineData("Tell Priya the go-live date")]
    [InlineData("Tell Priya the new launch date")]
    [InlineData("Pick a date for the launch")]
    [InlineData("Check delivery dates on last order")]
    public void A_rate_a_sheet_or_a_date_the_owner_reports_is_no_time_to_agree(string summary)
    {
        Assert.False(DraftStanceCheck.AsksToAgreeTime(summary), summary);
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, "Thanks. Which agency do you mean?", summary));
    }

    [Fact] // the owner's note may say what to ask (#208 review): with a note AskOffTime doesn't apply
    public void An_ask_the_note_asks_for_is_not_off_the_time()
    {
        const string summary = "Agree time for planning session with Leo";
        const string draft = "Thanks, Leo. Will the session be in person or remote?";
        Assert.Contains(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, draft, summary));
        Assert.Empty(DraftStanceCheck.Check(DraftStance.Ask, draft, summary, "ask if it's in person"));
        Assert.Contains(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, draft, summary, "  "));
    }

    [Theory] // a "." between digits ends no sentence; "available" asks about time only of a person or with a time
    [InlineData("Thanks, Leo. Does 10.30 work for you?", true)]
    [InlineData("Thanks, Leo. Could we meet at 9.15 or later?", true)]
    [InlineData("Thanks, Leo. Are you available on Thursday?", true)]
    [InlineData("Thanks, Leo. Would you be available?", true)]
    [InlineData("Thanks, Leo. Is everyone free?", true)]
    [InlineData("Thanks, Leo. Is the agenda available yet?", false)]
    [InlineData("Thanks, Leo. Is a free parking space needed?", false)]
    [InlineData("Thanks, Leo. Version 2.1 has the agenda. Who else is coming?", false)]
    public void The_question_and_its_time_words_are_read_right(string draft, bool aboutTime) =>
        Assert.Equal(aboutTime, !DraftStanceCheck.Check(DraftStance.Ask, draft, "Agree time for planning session with Leo").Contains(StanceProblem.AskOffTime));

    [Theory] // part 3j (#208 review): a vague word about the mail's event is no reply time
    [InlineData("Thanks for letting me know the new portal launches soon. Yes, I'll test it.")]
    [InlineData("Yes, I'll review the soon to be released policy.")]
    [InlineData("Yes, I'll test the portal, which launches soon.")]
    [InlineData("Yes, I'll test it, but the portal launches soon.")]
    [InlineData("Yes, I know that the portal goes live shortly and I'll test it.")]
    [InlineData("Yes, I'll join the call. The results are due later.")]
    [InlineData("Yes, I'll take the first thing on the list.")]
    [InlineData("Yes, I'll send them first thing tomorrow.")]
    public void A_vague_word_on_the_mails_event_passes(string draft)
    {
        const string summary = "Test the new portal";
        var expected = draft.Contains("tomorrow") ? "tomorrow" : null;
        Assert.Equal(expected, DraftReplyCheck.MailOnlyTime(draft, summary, null));
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, summary, "tomorrow"));
    }

    [Theory] // ... and one that governs the owner's own action is held, the new words too
    [InlineData("Yes, I'll test it soon.", "soon")]
    [InlineData("Yes, I'll get it to you asap.", "asap")]
    [InlineData("Thanks, I'll look at it and come back to you shortly.", "shortly")]
    [InlineData("Yes, I'll test it, hopefully soon.", "soon")]
    [InlineData("Soon, I'll test it.", "Soon")]
    [InlineData("Yes, will do shortly.", "shortly")]
    [InlineData("Yes, shortly.", "shortly")]
    [InlineData("Yes, I'll send it first thing.", "first thing")]
    [InlineData("Yes, I'll reply in due course.", "in due course")]
    [InlineData("Yes, I'll reply promptly.", "promptly")]
    [InlineData("Yes, I'll send it soon-ish.", "soon-ish")]
    [InlineData("Yes, I'll send it soonish.", "soonish")]
    [InlineData("Yes, I'll send it a.s.a.p.", "a.s.a.p.")]
    [InlineData("Yes, I'll send it later.", "later")]
    [InlineData("Yes, I'll send it later on.", "later")]
    [InlineData("Thanks for the update. You'll hear from me shortly.", "shortly")]
    [InlineData("Yes, I'll test the portal that launches soon and get back to you shortly.", "shortly")]
    [InlineData("Yes, I'll review soon to be released policy.", "soon")] // part 3l: no "the/a/an", so the person counts
    public void A_vague_time_on_the_owners_action_is_held(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Test the new portal", null));
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, "Test the new portal", "soon"));
    }

    [Theory] // part 3l (#210 audit): the person check runs first; "this", "these", "your" are no event's determiner;
    // "soon - ..." and "soon to go over" are the owner's; a payment going ahead or a refund expected is the owner's report
    [InlineData("Thanks Sam, I'll look into this shortly.", "shortly")]
    [InlineData("I'll handle these right away.", "right away")]
    [InlineData("Thanks, we'll review your soon to be sent figures.", "soon")]
    [InlineData("I'll send it over soon - just finishing the figures.", "soon")]
    [InlineData("I'll call you soon to go over the details.", "soon")]
    [InlineData("Sending it over soon - just finishing the figures.", "soon")]
    [InlineData("Yes, the payment goes ahead shortly.", "shortly")]
    [InlineData("Yes, the refund is expected soon.", "soon")]
    [InlineData("Thanks for the report. It's soon to be reviewed.", "soon")]
    public void Part_3l_vague_times_the_owner_gives_are_held(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Confirm the refund to Sam", null));
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, acknowledge: true, "Confirm the refund to Sam", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Yes, $"Hi Sam,\n\n{draft}\n\nBest,\nMay", "Confirm the refund to Sam"));
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, "Confirm the refund to Sam", "soon"));
    }

    [Theory] // part 3l: "the soon to be released policy" still names the mail's thing; the portal's own event still passes
    [InlineData("Thanks, I'll read the soon to be released policy.")]
    [InlineData("Thanks. The portal is soon to launch.")]
    [InlineData("Thanks. The new portal launches soon.")]
    public void Part_3l_the_mails_event_still_passes(string draft) =>
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, acknowledge: true, "Test the new portal", null));

    [Theory] // part 3l (#210 audit): a Task line's "tomorrow morning" or "Friday morning" allows "in the morning"
    [InlineData("Call Sam tomorrow morning", "Yes, I'll call in the morning.", null)]
    [InlineData("Call Sam Friday afternoon", "Yes, I'll call Friday in the afternoon.", "in the afternoon")]
    [InlineData("Call Sam Friday morning", "Yes, I'll call in the morning.", "in the morning")]
    [InlineData("Call Sam this morning", "Yes, I'll call in the morning.", "in the morning")]
    [InlineData("Call Sam this morning", "Yes, I'll call this morning.", null)]
    [InlineData("Call Sam tomorrow afternoon", "Yes, I'll call in the afternoon.", null)]
    [InlineData("Call Sam tomorrow", "Yes, I'll call in the morning.", "in the morning")]
    [InlineData("Call Sam tomorrow morning", "Yes, I'll call in the afternoon.", "in the afternoon")]
    public void A_task_lines_day_part_allows_in_the_morning(string summary, string draft, string? phrase) =>
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, summary, null));

    [Fact] // part 3l (#210 audit)
    public void Is_the_agenda_available_asks_about_no_time()
    {
        Assert.Contains(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. Is the agenda available?", "Agree time for planning session with Leo"));
        Assert.Contains(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. Will the agenda be available?", "Agree time for planning session with Leo"));
        Assert.Contains(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. Is it available?", "Agree time for planning session with Leo"));
        Assert.DoesNotContain(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. Is the room available?", "Agree time for planning session with Leo"));
        Assert.DoesNotContain(StanceProblem.AskOffTime, DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. Is everyone free?", "Agree time for planning session with Leo"));
    }

    [Theory] // part 3l (#210 audit): postponing by a span is a move to a time
    [InlineData("Postpone the review by a week", true)]
    [InlineData("Postpone the planning call by two days", true)]
    [InlineData("Delay the demo by a few days", true)]
    [InlineData("Postpone the order by email", false)]
    public void Postpone_by_a_span_is_a_time_agree_task_for_the_check_only(string summary, bool expected)
    {
        Assert.Equal(expected, DraftStanceCheck.MovesByASpan(summary));
        Assert.False(DraftStanceCheck.AsksToAgreeTime(summary)); // the prompt's reading, unchanged (part 3l)
        Assert.Equal(expected, DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. What should be included in the agenda?", summary)
            .Contains(StanceProblem.AskOffTime));
    }


    [Theory] // part 3k (#210 review): a vague time counts by default; these used to be caught and must be again
    [InlineData("Thanks, Sam. You'll have it soon.", "soon")]
    [InlineData("It'll be with you shortly.", "shortly")]
    [InlineData("I'm sending it right away.", "right away")]
    [InlineData("I'm working on it and it'll be ready soon.", "soon")]
    [InlineData("Thanks. The update will follow soon.", "soon")]
    [InlineData("Thanks. The new files follow soon.", "soon")]
    [InlineData("Thanks, I'll send it soon to Sam.", "soon")]
    [InlineData("Thanks. Report coming soon.", "soon")]
    public void A_vague_time_counts_unless_it_names_the_mails_event(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, acknowledge: true, "Send Sam the report", null));
        Assert.Contains(StanceProblem.MailOnlyTime, DraftStanceCheck.Check(DraftStance.Acknowledge, $"Hi Sam,\n\n{draft}\n\nBest,\nMay", "Send Sam the report"));
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, acknowledge: true, "Send Sam the report", "soon"));
    }

    [Theory] // part 3k: "in the morning" and "first thing in the morning" are times
    [InlineData("Yes, I'll send it first thing in the morning.", "first thing in the morning")]
    [InlineData("Yes, I'll send it in the morning.", "in the morning")]
    [InlineData("Yes, I'll call in the afternoon.", "in the afternoon")]
    public void In_the_morning_is_a_time(string draft, string phrase)
    {
        Assert.Equal(phrase, DraftReplyCheck.MailOnlyTime(draft, "Send Sam the report", null));
        Assert.Null(DraftReplyCheck.MailOnlyTime(draft, "Send Sam the report", phrase));
    }

    [Theory] // part 3k (#210 review): free or available of anyone at the end of the question asks about time
    [InlineData("Thanks, Leo. Are you both free?", true)]
    [InlineData("Thanks, Leo. Is Leo free?", true)]
    [InlineData("Thanks, Leo. Would the team be available?", true)]
    [InlineData("Thanks, Leo. Is Ana free then?", true)]
    [InlineData("Thanks, Leo. Is the agenda available yet?", false)]
    [InlineData("Thanks, Leo. Is a free parking space needed?", false)]
    [InlineData("Thanks, Leo. Is the room free of charge for guests?", false)]
    public void Free_or_available_of_anyone_asks_about_time(string draft, bool aboutTime) =>
        Assert.Equal(aboutTime, !DraftStanceCheck.Check(DraftStance.Ask, draft, "Agree time for planning session with Leo").Contains(StanceProblem.AskOffTime));

    [Theory] // part 3k (#210 review): the cases the part 3i pattern caught, and A-d086's move to a time
    [InlineData("Find a time to discuss the budget")]
    [InlineData("Find a time to review the draft")]
    [InlineData("Confirm a slot next week")]
    [InlineData("Confirm a date on Friday")]
    [InlineData("Agree a date for Sam's leaving drinks")]
    [InlineData("Agree a date for Sam’s leaving drinks")]
    [InlineData("Move budget review to Tuesday 14:00")]
    [InlineData("Reschedule the call with Max to next week")]
    [InlineData("Push the demo back to Friday")]
    [InlineData("Bring the review forward to Monday morning")]
    [InlineData("Tell Ruth when you’re free")]
    public void Restored_and_moved_times_are_time_agree_tasks(string summary) =>
        Assert.True(DraftStanceCheck.AsksToAgreeTime(summary), summary);

    [Theory]
    [InlineData("Confirm the day rate with the agency")]
    [InlineData("Confirm time sheets for March")]
    [InlineData("Tell Priya the go-live date")]
    [InlineData("Confirm the date to Priya")]
    [InlineData("Move the files to the shared drive")]
    [InlineData("Push the release to the next sprint")]
    public void Rates_sheets_reports_and_other_moves_are_not(string summary) =>
        Assert.False(DraftStanceCheck.AsksToAgreeTime(summary), summary);

    [Theory] // part 3k (A-d086): "at that time" refers to a time and doesn't ask about one
    [InlineData("Thanks. Which budget item or area do you need reviewed at that time?", false)]
    [InlineData("Thanks. Will the whole team join at the same time?", false)]
    [InlineData("Thanks. Does that time still work for you?", true)]
    [InlineData("Thanks. What time works for you?", true)]
    public void At_that_time_asks_about_no_time(string draft, bool aboutTime) =>
        Assert.Equal(aboutTime, !DraftStanceCheck.Check(DraftStance.Ask, draft, "Move budget review to Tuesday 14:00").Contains(StanceProblem.AskOffTime));

    [Theory] // part 3k (#210 review): only a note that says what to ask switches AskOffTime off
    [InlineData("not Monday", true)]
    [InlineData("mornings only", true)]
    [InlineData("any day but Friday", true)]
    [InlineData("I'm away next week", true)]
    [InlineData("ask if it's in person", false)]
    [InlineData("ask about the agenda", false)]
    [InlineData("not Monday, I'm in Leeds", true)] // part 3l: a place is no question to ask
    [InlineData("check whether it's in person", false)]
    [InlineData("not Monday if possible", true)]
    [InlineData("Tuesday?", true)] // part 3l (#210 audit): a note that only proposes a day or time
    [InlineData("How about Thursday?", true)]
    [InlineData("what about 3pm?", true)]
    [InlineData("Tuesday or Wednesday, whichever works?", true)]
    [InlineData("which room?", false)]
    [InlineData("is it in person?", false)]
    [InlineData("check if the agenda is ready", false)]
    public void A_note_with_only_a_time_keeps_the_ask_on_the_time(string note, bool refused)
    {
        var problems = DraftStanceCheck.Check(DraftStance.Ask, "Thanks, Leo. What should be included in the agenda?",
            "Agree time for planning session with Leo", note);
        Assert.Equal(refused, problems.Contains(StanceProblem.AskOffTime));
    }
}
